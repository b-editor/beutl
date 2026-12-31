using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Beutl.Editor;
using Beutl.Logging;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Speech;

/// <summary>A part of a media file, in seconds.</summary>
public readonly record struct SpeechRange(double Start, double End)
{
    /// <summary>Whether a time is in it.</summary>
    public bool Contains(double time) => time >= Start && time < End;
}

/// <summary>A subtitle that was made from words, and changes with them.</summary>
/// <param name="Scene">The scene that it is in.</param>
/// <param name="Elements">Its elements, or none while all of its words are cut.</param>
/// <param name="Start">Where its words begin in the sound, in seconds.</param>
/// <param name="End">Where they end.</param>
/// <param name="Text">What it said when it was last changed with the words. One that says something else was edited by hand.</param>
/// <param name="Length">How long it lasted then, in seconds of the scene.</param>
/// <param name="At">Where it was in the scene then, in seconds, by which two places that play the same words are told apart.</param>
/// <param name="Template">What it looks like.</param>
public sealed record SpeechSubtitle(
    Guid Scene, ImmutableArray<Guid> Elements, double Start, double End, string Text, double Length, double At, string Template);

/// <summary>What is said in a media file, as far as it was listened to. The times are those of the file.</summary>
public sealed record Transcript(ImmutableArray<SpeechRange> Ranges, ImmutableArray<SpeechWord> Words)
{
    // Parts that nearly touch are one: a frame between two elements holds no word.
    private const double Tolerance = 0.25;

    /// <summary>What was cut out of the scene by its words. An element whose edge is at such a part shows its words there.</summary>
    public ImmutableArray<SpeechRange> Cuts { get; init; } = [];

    /// <summary>The subtitles that were made from the words, in all scenes.</summary>
    public ImmutableArray<SpeechSubtitle> Subtitles { get; init; } = [];

    /// <summary>The language that was last chosen to listen to it, or null for one from before there was a choice, which was Japanese.</summary>
    public string? Language { get; init; }

    /// <summary>One of nothing.</summary>
    public static Transcript Empty { get; } = new([], []);

    /// <summary>The parts of a range that were not listened to yet.</summary>
    public IReadOnlyList<SpeechRange> FindMissing(SpeechRange range)
    {
        var missing = new List<SpeechRange>();
        double at = range.Start;
        foreach (SpeechRange known in Ranges)
        {
            if (known.End <= at || known.Start >= range.End)
                continue;
            if (known.Start - at > Tolerance)
                missing.Add(new SpeechRange(at, known.Start));
            at = Math.Max(at, known.End);
        }

        if (range.End - at > Tolerance)
            missing.Add(new SpeechRange(at, range.End));
        return missing;
    }

    /// <summary>The same with what was just heard in a part, in place of what was known of it.</summary>
    public Transcript With(SpeechRange range, IEnumerable<SpeechWord> words)
    {
        ImmutableArray<SpeechWord> all =
        [
            .. Words.Where(word => !range.Contains((word.Start + word.End) / 2)).Concat(words).OrderBy(static word => word.Start),
        ];
        var ranges = new List<SpeechRange>();
        foreach (SpeechRange next in Ranges.Append(range).OrderBy(static part => part.Start))
        {
            if (ranges.Count > 0 && next.Start - ranges[^1].End <= Tolerance)
                ranges[^1] = ranges[^1] with { End = Math.Max(ranges[^1].End, next.End) };
            else
                ranges.Add(next);
        }

        return this with { Ranges = [.. ranges], Words = all };
    }

    /// <summary>
    /// The same with other words in the place of some that follow each other, such as after a correction. Nothing changes where those are not
    /// there any more.
    /// </summary>
    public Transcript Replace(IReadOnlyList<SpeechWord> words, IReadOnlyList<SpeechWord> others)
    {
        int from = words.Count == 0 ? -1 : Words.IndexOf(words[0]);
        return from >= 0 && from + words.Count <= Words.Length && Words.Skip(from).Take(words.Count).SequenceEqual(words)
            ? this with { Words = Words.RemoveRange(from, words.Count).InsertRange(from, others) }
            : this;
    }

    /// <summary>The same with a part of the sound in one subtitle, the first one that has some of it, before its words become a single one.</summary>
    public Transcript WithOneSubtitle(SpeechRange part)
    {
        return this with
        {
            Subtitles =
            [
                .. Subtitles.Select(subtitle => !HasSome(subtitle) ? subtitle
                    : Subtitles.Any(other => other.Scene == subtitle.Scene && HasSome(other) && other.Start < subtitle.Start)
                        ? subtitle with { Start = part.End, End = Math.Max(subtitle.End, part.End) }
                        : subtitle with { Start = Math.Min(subtitle.Start, part.Start), End = Math.Max(subtitle.End, part.End) }),
            ],
        };

        bool HasSome(SpeechSubtitle subtitle) => subtitle.Start < part.End && subtitle.End > part.Start;
    }

    /// <summary>
    /// The same with subtitles that go from the ranges of some to those of others, which are the same ones in the same order. What else has
    /// changed in them since then stays.
    /// </summary>
    public Transcript WithRanges(IReadOnlyList<SpeechSubtitle> from, IReadOnlyList<SpeechSubtitle> to)
        => this with
        {
            Subtitles =
            [
                .. Subtitles.Select(subtitle =>
                {
                    for (int i = 0; i < from.Count; i++)
                    {
                        if (from[i].Scene == subtitle.Scene && from[i].Start == subtitle.Start && from[i].End == subtitle.End
                            && from[i].Elements.SequenceEqual(subtitle.Elements))
                        {
                            return subtitle with { Start = to[i].Start, End = to[i].End };
                        }
                    }

                    return subtitle;
                }),
            ],
        };

    /// <summary>The same with another part that was cut out of the scene.</summary>
    public Transcript WithCut(SpeechRange cut)
    {
        SpeechRange[] near = [.. Cuts.Where(known => known.Start <= cut.End && known.End >= cut.Start)];
        var whole = new SpeechRange(near.Append(cut).Min(static part => part.Start), near.Append(cut).Max(static part => part.End));
        return this with { Cuts = [.. Cuts.Except(near).Append(whole).OrderBy(static part => part.Start)] };
    }

    /// <summary>The same with a part that is in the scene again.</summary>
    public Transcript WithoutCut(SpeechRange back)
        => this with
        {
            Cuts =
            [
                .. Cuts.SelectMany(cut => cut.End <= back.Start || cut.Start >= back.End
                        ? [cut]
                        : new[] { cut with { End = back.Start }, cut with { Start = back.End } })
                    .Where(static cut => cut.End - cut.Start > 0.001),
            ],
        };
}

[JsonSerializable(typeof(Transcript))]
[JsonSerializable(typeof(TranscriptFileVersion))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
internal sealed partial class TranscriptJson : JsonSerializerContext;

internal sealed record TranscriptFileVersion(int Version);

// What a file says. Nobody writes over one that is kept: a later version of Beutl has made it, or it cannot be read right now.
internal readonly record struct TranscriptFile(Transcript? Transcript, bool IsKept = false);

// The transcripts of the media of a project, one file for each, named by what is in the media. A moved file keeps its own. They come with
// projects that others made, so nothing in them is taken for granted.
internal static class TranscriptFiles
{
    // What this version reads and writes. A change that it could not read raises it.
    private const int CurrentVersion = 1;
    // Weeks of speech.
    private const long MaxLength = 256 * 1024 * 1024;
    // In seconds, far more than a media file has and little enough for every time that is worked out from it.
    private const double MaxTime = 10_000_000;
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(TranscriptFiles).FullName!);
    // Words stay readable in the version history.
    private static readonly TranscriptJson s_json = new(new JsonSerializerOptions(TranscriptJson.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    // By which it is known whether somebody else has written the file, such as the version history. The default for one that is not there.
    public static FileStamp GetStamp(string project, string key)
        => ProjectTranscriptFiles.GetPath(project, key) is { } path ? FileStamp.Of(path) : default;

    // Null for one that nobody can read right now.
    public static TranscriptFile? Read(string project, string key)
    {
        try
        {
            if (ProjectTranscriptFiles.GetPath(project, key) is not { } path || new FileInfo(path) is not { Exists: true, LinkTarget: null, Length: <= MaxLength })
                return new TranscriptFile(null);
            byte[] text;
            // Whoever replaces the file meanwhile, such as Git, is not held up.
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                text = new byte[stream.Length];
                stream.ReadExactly(text);
            }

            // Some editors begin a file with a byte order mark.
            ReadOnlySpan<byte> json = text.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? text.AsSpan(Encoding.UTF8.Preamble.Length) : text;
            if (JsonSerializer.Deserialize(json, s_json.TranscriptFileVersion) is { Version: > CurrentVersion })
            {
                s_logger.LogWarning("A transcript is from a later version of Beutl, so it is left as it is");
                return new TranscriptFile(null, IsKept: true);
            }

            Transcript? read = JsonSerializer.Deserialize(json, s_json.Transcript);
            if (read is { Cuts.IsDefault: true })
                read = read with { Cuts = [] };
            if (read is { Subtitles.IsDefault: true })
                read = read with { Subtitles = [] };
            return new TranscriptFile(read != null && IsValid(read) ? read : null);
        }
        catch (JsonException)
        {
            // It is made again.
            return new TranscriptFile(null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // One that cannot be written, as in a project that is read-only, is there until Beutl is closed.
    public static void Write(string project, string key, Transcript transcript)
    {
        try
        {
            if (ProjectTranscriptFiles.GetPath(project, key) is not { } path)
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            byte[] text = ToBytes(transcript);
            JsonHelper.WriteAtomically(path, writer => writer.WriteRawValue(text, skipInputValidation: true), journal: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "A transcript could not be saved with its project");
        }
    }

    // Each word has a line of its own, so that the version history keeps and shows only what has changed.
    private static byte[] ToBytes(Transcript transcript)
    {
        var text = new StringBuilder("{\n");
        text.Append(CultureInfo.InvariantCulture, $"  \"version\": {CurrentVersion}");
        if (transcript.Language is { } language)
            text.Append(",\n  \"language\": ").Append(JsonSerializer.Serialize(language, s_json.String));
        Add("ranges", transcript.Ranges, s_json.SpeechRange);
        Add("words", transcript.Words, s_json.SpeechWord);
        Add("cuts", transcript.Cuts, s_json.SpeechRange);
        Add("subtitles", transcript.Subtitles, s_json.SpeechSubtitle);
        return Encoding.UTF8.GetBytes(text.Append("\n}\n").ToString());

        void Add<T>(string name, ImmutableArray<T> items, JsonTypeInfo<T> type)
            => text.Append(",\n  \"").Append(name).Append("\": [")
                .AppendJoin(',', items.Select(item => "\n    " + JsonSerializer.Serialize(item, type)))
                .Append(items.IsEmpty ? "]" : "\n  ]");
    }

    // In the order of time, as everything that reads it expects.
    private static bool IsValid(Transcript transcript)
    {
        if (transcript.Ranges.IsDefault || transcript.Words.IsDefault)
            return false;
        double last = double.NegativeInfinity;
        foreach (SpeechWord? word in transcript.Words)
        {
            if (word is not { Text.Length: > 0 } || word.Start < last || word.End < word.Start || !IsTime(word.Start) || !IsTime(word.End))
                return false;
            last = word.Start;
        }

        return IsInOrder(transcript.Ranges) && IsInOrder(transcript.Cuts) && transcript.Subtitles.All(static subtitle => subtitle is
        {
            Elements.IsDefault: false, Text: not null, Template: not null,
        } && IsTime(subtitle.Start) && IsTime(subtitle.End) && IsTime(subtitle.Length) && IsTime(subtitle.At));
    }

    private static bool IsTime(double seconds) => Math.Abs(seconds) <= MaxTime;

    private static bool IsInOrder(ImmutableArray<SpeechRange> ranges)
    {
        double last = double.NegativeInfinity;
        foreach (SpeechRange range in ranges)
        {
            if (range.Start < last || range.End < range.Start || !IsTime(range.Start) || !IsTime(range.End))
                return false;
            last = range.End;
        }

        return true;
    }
}
