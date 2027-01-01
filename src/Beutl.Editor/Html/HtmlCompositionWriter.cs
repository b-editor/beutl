using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Beutl.Editor.Html;

/// <summary>What to change about one clip of a composition; what is null is left as the file has it.</summary>
internal sealed record HtmlClipEdit(string ClipId)
{
    /// <summary>Where the clip starts in the composition, in seconds.</summary>
    public double? Start { get; init; }

    /// <summary>What <see cref="Start"/> is written from when that changes; null keeps the clip that the file names, or none.</summary>
    public HtmlClipLink? Link { get; init; }

    public double? Duration { get; init; }

    public int? TrackIndex { get; init; }

    /// <summary>Written to the <c>style</c> attribute of the clip, which the page's own rules do not outweigh.</summary>
    public int? ZIndex { get; init; }

    public double? MediaStart { get; init; }

    public double? PlaybackRate { get; init; }

    public double? Volume { get; init; }
}

/// <summary>The clip that another one is to follow with its start; null for a start in seconds.</summary>
internal readonly record struct HtmlClipLink(string? ClipId);

/// <summary>The text of a composition after an edit, and what could not be done.</summary>
internal sealed record HtmlWriteResult(string Text, IReadOnlyList<string> Problems)
{
    public bool IsChanged(string original) => !string.Equals(original, Text, StringComparison.Ordinal);
}

/// <summary>The sound of a video that got a clip of its own.</summary>
/// <param name="ClipId">The id of the video.</param>
/// <param name="SoundId">The id of the new clip.</param>
/// <param name="Inserted">The text that was put after the video.</param>
/// <param name="TagBefore">The start tag of the video before it.</param>
/// <param name="TagAfter">The start tag of the video after it.</param>
internal sealed record HtmlSoundApart(string ClipId, string SoundId, string Inserted, string TagBefore, string TagAfter);

/// <summary>
/// Changes the attributes of a composition's clips, and the defaults of its variables, in its text and nowhere else: every other
/// byte of the file stays where it was.
/// </summary>
/// <remarks>
/// <para>
/// A start that follows another clip keeps following it: <c>intro + 0.5</c> that moves to a second later becomes <c>intro + 1.5</c>,
/// so that the clip still follows <c>intro</c> when that is moved or trimmed. A number of seconds is written as the shortest decimal
/// of at most six places.
/// </para>
/// <para>
/// An attribute that is not there is added at the end of the tag, and one that is there has its value replaced and nothing else,
/// whatever quotes it has. A <c>z-index</c> goes to the clip's own <c>style</c> attribute, which an inline declaration is above the
/// rules of the page for; a rule that says <c>!important</c> is answered with an inline one that does too.
/// </para>
/// </remarks>
internal static class HtmlCompositionWriter
{
    // Two seconds that differ by less than this are the same, as far as a file that is written with six places goes.
    public const double Tolerance = 2e-6;

    private const string SoundSuffix = "-audio";

    // What says when and how a video plays its file, for its sound as well.
    private static readonly string[] s_soundAttributes =
        ["data-start", "data-duration", "data-media-start", "data-playback-start", "data-playback-rate", "data-volume"];

    private static readonly JsonSerializerOptions s_readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Applies the edits to the text of a composition.</summary>
    /// <param name="html">The text of the file.</param>
    /// <param name="edits">What to change, by clip id.</param>
    /// <param name="mediaLength">As for <see cref="HtmlCompositionReader.Read(string, Func{string, double?}?)"/>.</param>
    public static HtmlWriteResult Apply(string html, IReadOnlyList<HtmlClipEdit> edits, Func<string, double?>? mediaLength = null)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(edits);
        if (edits.Count == 0)
        {
            return new HtmlWriteResult(html, []);
        }

        HtmlDocument document = HtmlDocument.Parse(html);
        HtmlComposition composition = HtmlCompositionReader.Read(document, mediaLength);
        HtmlElement? root = HtmlCompositionReader.FindRoot(document);
        var styles = new HtmlStyles(document);
        var problems = new List<string>();
        var patches = new PatchSet(html);
        var elements = FindClipElements(document, root);
        var editsById = new Dictionary<string, HtmlClipEdit>(StringComparer.Ordinal);
        foreach (HtmlClipEdit edit in edits)
        {
            editsById[edit.ClipId] = edit;
        }

        Dictionary<string, double?> effectiveStarts = ResolveStarts(composition, editsById);
        HashSet<string> followers = FindFollowers(composition, editsById);

        foreach (HtmlClipEdit edit in edits)
        {
            HtmlClipInfo? info = composition.Clips.FirstOrDefault(c => c.Id == edit.ClipId);
            if (info is null || !elements.TryGetValue(edit.ClipId, out HtmlElement? element))
            {
                problems.Add($"The composition has no clip '{edit.ClipId}'.");
                continue;
            }

            EditTiming(patches, composition, effectiveStarts, followers, editsById, info, element, edit, problems);
            if (edit.TrackIndex is { } track && (info.TrackIndex != track || !element.Has("data-track-index")))
            {
                patches.SetAttribute(element, "data-track-index", track.ToString(CultureInfo.InvariantCulture));
            }

            if (edit.ZIndex is { } z)
            {
                SetZIndex(patches, styles, element, z);
            }

            if (edit.MediaStart is { } mediaStart && info.Kind is HtmlClipKind.Video or HtmlClipKind.Audio)
            {
                string name = element.Has("data-media-start") || !element.Has("data-playback-start") ? "data-media-start" : "data-playback-start";
                if (!SameSeconds(info.MediaStart ?? 0, mediaStart) || !element.Has(name) && mediaStart != 0)
                {
                    patches.SetAttribute(element, name, FormatSeconds(mediaStart));
                }
            }

            if (edit.PlaybackRate is { } rate && info.Kind is HtmlClipKind.Video or HtmlClipKind.Audio
                && !SameSeconds(info.PlaybackRate ?? 1, rate))
            {
                patches.SetAttribute(element, "data-playback-rate", FormatSeconds(rate));
            }

            if (edit.Volume is { } volume && info.Kind is HtmlClipKind.Video or HtmlClipKind.Audio
                && !SameSeconds(info.Volume ?? 1, volume))
            {
                patches.SetAttribute(element, "data-volume", FormatSeconds(volume));
            }
        }

        return new HtmlWriteResult(patches.Apply(), problems);
    }

    // Where each clip starts once the edits are made: a clip that is edited starts where it is asked to, and one that follows a clip
    // starts where that one ends, wherever its end then is.
    internal static Dictionary<string, double?> ResolveStarts(HtmlComposition composition, Dictionary<string, HtmlClipEdit> edits)
    {
        var inputs = new List<HtmlCompositionReader.StartInput>(composition.Clips.Count);
        foreach (HtmlClipInfo clip in composition.Clips)
        {
            edits.TryGetValue(clip.Id, out HtmlClipEdit? edit);
            double? duration = edit?.Duration ?? clip.Duration;
            inputs.Add(edit?.Start is { } start
                ? new HtmlCompositionReader.StartInput(clip.Id, true, null, start, duration)
                : new HtmlCompositionReader.StartInput(
                    clip.Id,
                    clip.ReferenceId is not null || clip.IsStartResolved,
                    clip.ReferenceId,
                    clip.ReferenceId is null ? clip.Start : clip.ReferenceOffset,
                    duration));
        }

        return HtmlCompositionReader.ResolveStarts(inputs, []);
    }

    private static string? GetReference(HtmlClipInfo clip, HtmlClipEdit? edit) => edit?.Link is { } link ? link.ClipId : clip.ReferenceId;

    // The clips whose start can be measured from the one that it names, once the edits are made and the length of every video and sound is known, whose
    // file can be away for now. A start that leads to a clip that is gone, or back to the clip itself, never can.
    private static HashSet<string> FindFollowers(HtmlComposition composition, Dictionary<string, HtmlClipEdit> edits)
    {
        IEnumerable<HtmlCompositionReader.StartInput> inputs = composition.Clips.Select(clip => new HtmlCompositionReader.StartInput(
            clip.Id,
            clip.ReferenceId is not null || clip.IsStartResolved,
            GetReference(clip, edits.GetValueOrDefault(clip.Id)),
            Value: 0,
            edits.GetValueOrDefault(clip.Id)?.Duration ?? clip.Duration ?? (clip.Kind is HtmlClipKind.Video or HtmlClipKind.Audio ? 0 : null)));
        return [.. HtmlCompositionReader.ResolveStarts([.. inputs], []).Where(start => start.Value is not null).Select(start => start.Key)];
    }

    private static void EditTiming(
        PatchSet patches,
        HtmlComposition composition,
        Dictionary<string, double?> effectiveStarts,
        HashSet<string> followers,
        Dictionary<string, HtmlClipEdit> edits,
        HtmlClipInfo info,
        HtmlElement element,
        HtmlClipEdit edit,
        List<string> problems)
    {
        if (edit.Start is { } start)
        {
            // A name that leads nowhere gives way to the seconds, as nothing else can say where the clip is.
            bool isRelinked = GetReference(info, edit) != info.ReferenceId;
            if (GetReference(info, edit) is { } reference && followers.Contains(info.Id))
            {
                HtmlClipInfo? followed = composition.Clips.FirstOrDefault(c => c.Id == reference);
                double? followedDuration = followed is null ? null : edits.GetValueOrDefault(reference)?.Duration ?? followed.Duration;
                if (followed is null || followedDuration is null || effectiveStarts.GetValueOrDefault(reference) is not { } followedStart)
                {
                    problems.Add($"The clip '{info.Id}' follows '{reference}', whose end is not known; its start is not changed.");
                }
                else
                {
                    double offset = start - (followedStart + followedDuration.Value);
                    if (isRelinked || !SameSeconds(offset, info.ReferenceOffset) || !info.IsStartResolved)
                    {
                        patches.SetAttribute(element, "data-start", FormatReference(reference, offset));
                    }
                }
            }
            else if ((isRelinked && info.ReferenceId is not null) || !SameSeconds(info.Start, start) || !info.IsStartResolved)
            {
                patches.SetAttribute(element, "data-start", FormatSeconds(Math.Max(0, start)));
            }
        }

        if (edit.Duration is { } duration && (info.Duration is null || !SameSeconds(info.Duration.Value, duration)))
        {
            patches.SetAttribute(element, "data-duration", FormatSeconds(Math.Max(0, duration)));
        }
    }

    private static void SetZIndex(PatchSet patches, HtmlStyles styles, HtmlElement element, int z)
    {
        // What the cascade gives the clip now; nothing to write when it is the value asked for already.
        if (styles.GetZIndex(element) == z)
        {
            return;
        }

        string suffix = styles.IsZIndexImportantFromRule(element) ? " !important" : string.Empty;
        string declaration = $"z-index: {z.ToString(CultureInfo.InvariantCulture)}{suffix}";
        HtmlAttribute? style = element.Find("style");
        if (style is null)
        {
            patches.SetAttribute(element, "style", declaration);
            return;
        }

        if (!style.HasValue)
        {
            patches.ReplaceAttribute(style, "style", declaration);
            return;
        }

        string raw = element.Document.Text.Substring(style.ValueStart, style.ValueEnd - style.ValueStart);
        System.Text.RegularExpressions.Match existing = System.Text.RegularExpressions.Regex.Match(
            raw, @"(?<![\w-])z-index\s*:\s*[^;]*", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.RightToLeft);
        if (existing.Success)
        {
            // Only the value, so a comment or an order of declarations in the attribute is kept.
            int colon = raw.IndexOf(':', existing.Index);
            int valueStart = colon + 1;
            while (valueStart < existing.Index + existing.Length && char.IsWhiteSpace(raw[valueStart]))
            {
                valueStart++;
            }

            int valueEnd = existing.Index + existing.Length;
            while (valueEnd > valueStart && char.IsWhiteSpace(raw[valueEnd - 1]))
            {
                valueEnd--;
            }

            patches.ReplaceInValue(style, style.ValueStart + valueStart, style.ValueStart + valueEnd, $"{z.ToString(CultureInfo.InvariantCulture)}{suffix}");
            return;
        }

        // After the last declaration: past a semicolon that ends it, or with one in front of the new one.
        int last = raw.Length;
        while (last > 0 && char.IsWhiteSpace(raw[last - 1]))
        {
            last--;
        }

        string addition = last == 0 ? declaration : raw[last - 1] == ';' ? $" {declaration};" : $"; {declaration}";
        patches.ReplaceInValue(style, style.ValueStart + last, style.ValueStart + last, addition);
    }

    /// <summary>Whether <see cref="SetSoundApart"/> names the clip of the sound of a video so.</summary>
    public static bool IsSoundOf(string soundId, string clipId)
        => soundId.StartsWith(clipId + SoundSuffix, StringComparison.Ordinal)
           && soundId[(clipId.Length + SoundSuffix.Length)..] is var number
           && (number.Length == 0 || (number[0] == '-' && int.TryParse(number.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out _)));

    /// <summary>
    /// Gives the sound of a video a clip of its own, an <c>audio</c> element after the video that plays what the video says, and mutes the video.
    /// </summary>
    /// <param name="html">The text of the file.</param>
    /// <param name="clipId">The id of the video.</param>
    /// <returns>The text and what was done to it, or null where the video is no whole element with a sound.</returns>
    public static (string Text, HtmlSoundApart Sound)? SetSoundApart(string html, string clipId)
    {
        ArgumentNullException.ThrowIfNull(html);
        HtmlDocument document = HtmlDocument.Parse(html);
        if (!FindClipElements(document, HtmlCompositionReader.FindRoot(document)).TryGetValue(clipId, out HtmlElement? video)
            || video is not { Name: "video", EndTagStart: >= 0 }
            || video.Find("data-has-audio") is not { } hasAudio
            || HtmlCompositionReader.Read(document).Clips is not { } clips
            || clips.FirstOrDefault(clip => clip.Id == clipId) is not { Source: { } played })
        {
            return null;
        }

        // Clips that play at the same time are not to share a lane.
        int lane = Math.Min(clips.Max(clip => clip.TrackIndex ?? 0) + 1, HtmlClipLayers.MaxLane);

        var ids = document.Elements.Select(element => element.GetValue("id")).ToHashSet(StringComparer.Ordinal);
        string soundId = clipId + SoundSuffix;
        for (int i = 2; ids.Contains(soundId); i++)
        {
            soundId = $"{clipId}{SoundSuffix}-{i}";
        }

        // A variable that picks the file of the video goes on picking that of its sound, and the src beside it is what is left without one.
        HtmlElement? file = video.Has("src") || video.Has("data-var-src") ? video : video.Children.FirstOrDefault(child => child.Name == "source");
        HtmlAttribute? variable = file?.Find("data-var-src");
        string source = (variable is null ? null : file?.GetValue("src")) ?? played;

        // On a line of its own, as the video is.
        int line = html.LastIndexOf('\n', Math.Max(0, video.Start - 1)) + 1;
        string indent = html[line..video.Start];
        var inserted = new StringBuilder(string.IsNullOrWhiteSpace(indent) && line > 0 ? (line > 1 && html[line - 2] == '\r' ? "\r\n" : "\n") + indent : string.Empty)
            .Append($"<audio id=\"{EncodeForAttribute(soundId, '"')}\" src=\"{EncodeForAttribute(source, '"')}\"");
        foreach (HtmlAttribute? found in s_soundAttributes.Select(video.Find).Prepend(variable))
        {
            if (found is { } attribute)
            {
                inserted.Append(' ').Append(html, attribute.NameStart, attribute.End - attribute.NameStart);
            }
        }

        inserted.Append(CultureInfo.InvariantCulture, $" data-track-index=\"{lane}\"></audio>");

        var patches = new PatchSet(html);
        patches.ReplaceAttribute(hasAudio, "data-has-audio", "false");
        if (!video.Has("muted"))
        {
            int at = video.Attributes[^1].End;
            patches.Replace(at, at, " muted");
        }

        patches.Replace(video.End, video.End, inserted.ToString());
        string text = patches.Apply();
        return (text, new HtmlSoundApart(clipId, soundId, inserted.ToString(), html[video.Start..video.StartTagEnd], ReadTags(text)[clipId]));
    }

    /// <summary>Takes back what <see cref="SetSoundApart"/> has done, or returns null where the clip of the sound is no longer as it was made.</summary>
    public static string? PutSoundBack(string html, HtmlSoundApart sound)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(sound);
        HtmlDocument document = HtmlDocument.Parse(html);
        if (!FindClipElements(document, HtmlCompositionReader.FindRoot(document)).TryGetValue(sound.ClipId, out HtmlElement? video)
            || string.CompareOrdinal(html, video.End, sound.Inserted, 0, sound.Inserted.Length) != 0)
        {
            return null;
        }

        return TakeBack(
            html.Remove(video.End, sound.Inserted.Length),
            new[] { sound }.ToLookup(apart => apart.ClipId, apart => (apart.TagBefore, apart.TagAfter), StringComparer.Ordinal)).Text;
    }

    /// <summary>Reads the start tag of each clip, by the id of the clip.</summary>
    public static Dictionary<string, string> ReadTags(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        HtmlDocument document = HtmlDocument.Parse(html);
        return FindClipElements(document, HtmlCompositionReader.FindRoot(document))
            .ToDictionary(clip => clip.Key, clip => html[clip.Value.Start..clip.Value.StartTagEnd], StringComparer.Ordinal);
    }

    /// <summary>
    /// Takes back what writes have changed in the start tags of clips: each attribute that still is as a write left it becomes what it was before.
    /// </summary>
    /// <param name="html">The text of the file.</param>
    /// <param name="writes">The start tags before and after each write, by the id of the clip, with the last write first.</param>
    /// <returns>The text, and the ids of the clips whose tags are others in it.</returns>
    public static (string Text, IReadOnlyCollection<string> ClipIds) TakeBack(string html, ILookup<string, (string Before, string After)> writes)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(writes);
        HtmlDocument document = HtmlDocument.Parse(html);
        var patches = new PatchSet(html);
        var clipIds = new List<string>();
        foreach ((string id, HtmlElement element) in FindClipElements(document, HtmlCompositionReader.FindRoot(document)))
        {
            if (!writes.Contains(id))
            {
                continue;
            }

            Dictionary<string, string> found = ReadAttributes(element);
            var attributes = new Dictionary<string, string>(found, StringComparer.OrdinalIgnoreCase);
            foreach ((string before, string after) in writes[id])
            {
                Dictionary<string, string> earlier = ReadAttributes(HtmlDocument.Parse(before).Elements[0]);
                foreach ((string name, string written) in ReadAttributes(HtmlDocument.Parse(after).Elements[0]))
                {
                    if (attributes.GetValueOrDefault(name) != written)
                    {
                        continue;
                    }

                    if (earlier.TryGetValue(name, out string? text))
                    {
                        attributes[name] = text;
                    }
                    else
                    {
                        attributes.Remove(name);
                    }
                }
            }

            if (attributes.Count == found.Count && attributes.All(attribute => found[attribute.Key] == attribute.Value))
            {
                continue;
            }

            clipIds.Add(id);
            int end = element.NameEnd;
            foreach (HtmlAttribute attribute in element.Attributes)
            {
                string? text = attributes.GetValueOrDefault(attribute.Name);
                if (text != found[attribute.Name] && ReferenceEquals(element.Find(attribute.Name), attribute))
                {
                    // One that was added goes with the space in front of it.
                    patches.Replace(text is null ? end : attribute.NameStart, attribute.End, text ?? string.Empty);
                }

                end = attribute.End;
            }
        }

        return (patches.Apply(), clipIds);
    }

    // The text of each attribute, by its name. Of two that have one name the first counts.
    private static Dictionary<string, string> ReadAttributes(HtmlElement element)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (HtmlAttribute attribute in element.Attributes)
        {
            attributes.TryAdd(attribute.Name, element.Document.Text[attribute.NameStart..attribute.End]);
        }

        return attributes;
    }

    private static Dictionary<string, HtmlElement> FindClipElements(HtmlDocument document, HtmlElement? root)
    {
        var elements = new Dictionary<string, HtmlElement>(StringComparer.Ordinal);
        foreach (HtmlElement element in document.Elements)
        {
            if (HtmlCompositionReader.IsClipCandidate(element, root))
            {
                elements.TryAdd(element.GetValue("id")!, element);
            }
        }

        return elements;
    }

    /// <summary>The text of a number of seconds: at most six places, with no zeros at the end.</summary>
    public static string FormatSeconds(double seconds)
    {
        double rounded = Math.Round(seconds, 6, MidpointRounding.AwayFromZero);
        if (rounded == 0)
        {
            return "0";
        }

        return rounded.ToString("0.######", CultureInfo.InvariantCulture);
    }

    /// <summary>The text of a start that follows another clip: the id alone, or the id and the seconds after or before its end.</summary>
    public static string FormatReference(string referenceId, double offset)
    {
        double rounded = Math.Round(offset, 6, MidpointRounding.AwayFromZero);
        return rounded == 0
            ? referenceId
            : $"{referenceId} {(rounded < 0 ? '-' : '+')} {FormatSeconds(Math.Abs(rounded))}";
    }

    private static bool SameSeconds(double a, double b) => Math.Abs(a - b) <= Tolerance;

    /// <summary>The text of an attribute that holds <paramref name="text"/>, for the quote the attribute has.</summary>
    internal static string EncodeForAttribute(string text, char quote)
    {
        string encoded = text.Replace("&", "&amp;", StringComparison.Ordinal);
        return quote switch
        {
            '"' => encoded.Replace("\"", "&quot;", StringComparison.Ordinal),
            '\'' => encoded.Replace("'", "&#39;", StringComparison.Ordinal),
            // A value without quotes is quoted by whoever writes it, when what it holds needs them (see PatchSet.ReplaceInValue).
            _ => encoded,
        };
    }

    /// <summary>
    /// Sets the <c>default</c> of variables declared in <c>data-composition-variables</c>, by their ids; a variable that is not declared
    /// is reported and left alone.
    /// </summary>
    /// <param name="html">The text of the file.</param>
    /// <param name="defaults">The new defaults, by id, as JSON values.</param>
    public static HtmlWriteResult SetVariableDefaults(string html, IReadOnlyDictionary<string, JsonElement> defaults)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(defaults);
        HtmlDocument document = HtmlDocument.Parse(html);
        var patches = new PatchSet(html);
        var problems = new List<string>();
        var pending = new HashSet<string>(defaults.Keys, StringComparer.Ordinal);

        foreach (HtmlElement element in document.Elements)
        {
            if (pending.Count == 0)
            {
                break;
            }

            HtmlAttribute? attribute = element.Find("data-composition-variables");
            if (attribute is null || !attribute.HasValue || element.IsInert)
            {
                continue;
            }

            string raw = html.Substring(attribute.ValueStart, attribute.ValueEnd - attribute.ValueStart);
            var decoded = DecodedText.Create(raw);
            foreach (JsonDeclaration declaration in ReadDeclarations(decoded.Text))
            {
                if (!pending.Remove(declaration.Id))
                {
                    // Another attribute declared it first, or it is not asked for.
                    continue;
                }

                string json = JsonSerializer.Serialize(defaults[declaration.Id], s_readable);
                if (declaration.DefaultStart >= 0)
                {
                    patches.ReplaceInValue(
                        attribute,
                        attribute.ValueStart + decoded.RawIndex(declaration.DefaultStart),
                        attribute.ValueStart + decoded.RawIndex(declaration.DefaultEnd),
                        json);
                }
                else
                {
                    // Before the brace that closes the declaration: a comma if it has members, and the member.
                    string member = (declaration.HasMembers ? ", " : string.Empty) + "\"default\": " + json;
                    int insertAt = attribute.ValueStart + decoded.RawIndex(declaration.ClosingBrace);
                    patches.ReplaceInValue(attribute, insertAt, insertAt, member);
                }
            }
        }

        foreach (string id in pending)
        {
            problems.Add($"The composition declares no variable '{id}'.");
        }

        return new HtmlWriteResult(patches.Apply(), problems);
    }

    // One object of the array of a data-composition-variables, with where its default is in the text of the attribute.
    private sealed record JsonDeclaration(string Id, int DefaultStart, int DefaultEnd, int ClosingBrace, bool HasMembers);

    private static List<JsonDeclaration> ReadDeclarations(string json)
    {
        var found = new List<JsonDeclaration>();
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        // Byte offsets of the reader are turned into the character offsets of the text, through the characters before each.
        int CharOffset(long byteOffset) => Encoding.UTF8.GetCharCount(bytes, 0, (int)byteOffset);
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            {
                return found;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }

                string? id = null;
                int defaultStart = -1, defaultEnd = -1;
                bool hasMembers = false;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    // A property name; its value follows.
                    string name = reader.GetString() ?? string.Empty;
                    hasMembers = true;
                    reader.Read();
                    long valueStart = reader.TokenStartIndex;
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        reader.Skip();
                    }

                    long valueEnd = reader.BytesConsumed;
                    if (name == "id" && reader.TokenType == JsonTokenType.String)
                    {
                        id = reader.GetString();
                    }
                    else if (name == "default")
                    {
                        defaultStart = CharOffset(valueStart);
                        defaultEnd = CharOffset(valueEnd);
                    }
                }

                // The object ended: its closing brace is the byte just before what the reader has consumed.
                if (id is { Length: > 0 })
                {
                    found.Add(new JsonDeclaration(id, defaultStart, defaultEnd, CharOffset(reader.BytesConsumed - 1), hasMembers));
                }
            }
        }
        catch (JsonException)
        {
            // An attribute that is not JSON declares nothing, as the reader of declarations takes it.
        }

        return found;
    }

    // The text of an attribute with its character references decoded, and where each character of it came from.
    private sealed class DecodedText
    {
        private readonly List<int> _rawIndexes;

        private DecodedText(string text, List<int> rawIndexes)
        {
            Text = text;
            _rawIndexes = rawIndexes;
        }

        public string Text { get; }

        /// <summary>The place in the raw text of the character at <paramref name="decodedIndex"/>, or the end of it past the last.</summary>
        public int RawIndex(int decodedIndex) => _rawIndexes[Math.Min(decodedIndex, _rawIndexes.Count - 1)];

        public static DecodedText Create(string raw)
        {
            var text = new StringBuilder(raw.Length);
            var indexes = new List<int>(raw.Length + 1);
            int i = 0;
            while (i < raw.Length)
            {
                if (raw[i] == '&' && TryReadReference(raw, i, out char decoded, out int length))
                {
                    text.Append(decoded);
                    indexes.Add(i);
                    i += length;
                    continue;
                }

                text.Append(raw[i]);
                indexes.Add(i);
                i++;
            }

            // One past the last character, for a position at the very end.
            indexes.Add(raw.Length);
            return new DecodedText(text.ToString(), indexes);
        }

        private static bool TryReadReference(string raw, int start, out char decoded, out int length)
        {
            decoded = default;
            length = 0;
            int end = raw.IndexOf(';', start);
            if (end < 0 || end - start > 10)
            {
                return false;
            }

            string name = raw.Substring(start + 1, end - start - 1);
            switch (name)
            {
                case "quot": decoded = '"'; break;
                case "amp": decoded = '&'; break;
                case "lt": decoded = '<'; break;
                case "gt": decoded = '>'; break;
                case "apos": decoded = '\''; break;
                default:
                    if (name.Length > 1 && name[0] == '#'
                        && (name[1] is 'x' or 'X'
                            ? int.TryParse(name.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hex) && hex is > 0 and < 0xFFFF && (decoded = (char)hex) != 0
                            : int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number is > 0 and < 0xFFFF && (decoded = (char)number) != 0))
                    {
                        break;
                    }

                    return false;
            }

            length = end - start + 1;
            return true;
        }
    }

    // The replacements to make in a text, which are made together so that the places of all of them are those of the original.
    private sealed class PatchSet(string text)
    {
        private readonly List<(int Start, int End, string Text)> _patches = [];

        public void Replace(int start, int end, string replacement)
        {
            if (!(start == end && replacement.Length == 0))
            {
                _patches.Add((start, end, replacement));
            }
        }

        /// <summary>Sets the value of an attribute: replaces the one it has, or adds it at the end of the tag.</summary>
        public void SetAttribute(HtmlElement element, string name, string value)
        {
            if (element.Find(name) is { } attribute)
            {
                ReplaceAttribute(attribute, name, value);
                return;
            }

            int at = element.Attributes.Count > 0 ? element.Attributes[^1].End : element.NameEnd;
            Replace(at, at, $" {name}=\"{EncodeForAttribute(value, '"')}\"");
        }

        public void ReplaceAttribute(HtmlAttribute attribute, string name, string value)
        {
            if (attribute.HasValue)
            {
                ReplaceInValue(attribute, attribute.ValueStart, attribute.ValueEnd, value);
            }
            else
            {
                // An attribute that had no value: the name stays, and gets one.
                Replace(attribute.End, attribute.End, $"=\"{EncodeForAttribute(value, '"')}\"");
            }
        }

        /// <summary>
        /// Replaces a part of the value of an attribute with <paramref name="replacement"/>, which is text, and is written for the quote that
        /// the attribute has. A value that has no quotes and is not one any longer (it holds a space, a quote or another character that
        /// ends it) gets quotes around the whole of it.
        /// </summary>
        /// <param name="attribute">The attribute, which has a value.</param>
        /// <param name="start">Where the part starts, in the text of the file.</param>
        /// <param name="end">Where the part ends, in the text of the file.</param>
        /// <param name="replacement">The text that takes its place.</param>
        public void ReplaceInValue(HtmlAttribute attribute, int start, int end, string replacement)
        {
            if (attribute.Quote is '"' or '\'')
            {
                Replace(start, end, EncodeForAttribute(replacement, attribute.Quote));
                return;
            }

            string raw = text.Substring(attribute.ValueStart, attribute.ValueEnd - attribute.ValueStart);
            string merged = string.Concat(
                raw.AsSpan(0, start - attribute.ValueStart), EncodeForAttribute(replacement, '"'), raw.AsSpan(end - attribute.ValueStart));
            Replace(attribute.ValueStart, attribute.ValueEnd, NeedsQuotes(merged) ? "\"" + merged + "\"" : merged);
        }

        // What an attribute value may not hold when it has no quotes, and that it may not be empty.
        private static bool NeedsQuotes(string value)
            => value.Length == 0 || value.AsSpan().IndexOfAny(" \t\r\n\f\"'=<>`") >= 0;

        public string Apply()
        {
            if (_patches.Count == 0)
            {
                return text;
            }

            // Insertions at one place go in the order they were made; the rest from the end, so that places stay good.
            var ordered = _patches.Select((p, index) => (p.Start, p.End, p.Text, Index: index))
                .OrderByDescending(p => p.Start).ThenByDescending(p => p.Index).ToList();
            var builder = new StringBuilder(text);
            int floor = int.MaxValue;
            foreach ((int start, int end, string replacement, _) in ordered)
            {
                if (end > floor)
                {
                    throw new InvalidOperationException("Two changes to the same part of the text.");
                }

                builder.Remove(start, end - start);
                builder.Insert(start, replacement);
                floor = start;
            }

            return builder.ToString();
        }
    }
}
