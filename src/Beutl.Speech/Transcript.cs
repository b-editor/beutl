using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Speech;

/// <summary>A part of a media file, in seconds.</summary>
public readonly record struct SpeechRange(double Start, double End)
{
    /// <summary>Whether a time is in it.</summary>
    public bool Contains(double time) => time >= Start && time < End;
}

/// <summary>What is said in a media file, as far as it was listened to. The times are those of the file.</summary>
public sealed record Transcript(ImmutableArray<SpeechRange> Ranges, ImmutableArray<SpeechWord> Words)
{
    // Parts that nearly touch are one: a frame between two elements holds no word.
    private const double Tolerance = 0.25;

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

        return new Transcript([.. ranges], all);
    }

    /// <summary>The same with other letters for some words, which were heard wrong. The sound stays theirs.</summary>
    public Transcript Correct(SpeechWord first, SpeechWord last, string text)
    {
        int from = Words.IndexOf(first);
        int to = Words.IndexOf(last);
        if (from < 0 || to < from)
            return this;
        var corrected = new SpeechWord(text, first.Start, last.End);
        return this with { Words = Words.RemoveRange(from, to - from + 1).Insert(from, corrected) };
    }
}

[JsonSerializable(typeof(Transcript))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
internal sealed partial class TranscriptJson : JsonSerializerContext;

// The transcripts of the media of a project, one file for each, named by what is in the media. A moved file keeps its own. They come with
// projects that others made, so nothing in them is taken for granted.
internal static class TranscriptFiles
{
    private const string FolderName = "transcripts";
    // Weeks of speech.
    private const long MaxLength = 256 * 1024 * 1024;
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(TranscriptFiles).FullName!);

    // Null where a link would have files written outside of the project.
    private static string? GetPath(string project, string key)
    {
        string own = Path.Combine(project, ".beutl");
        string folder = Path.Combine(own, FolderName);
        return new DirectoryInfo(own).LinkTarget == null && new DirectoryInfo(folder).LinkTarget == null
            ? Path.Combine(folder, key + ".json")
            : null;
    }

    public static Transcript? Read(string project, string key)
    {
        try
        {
            if (GetPath(project, key) is not { } path || new FileInfo(path) is not { Exists: true, LinkTarget: null, Length: <= MaxLength })
                return null;
            using FileStream stream = File.OpenRead(path);
            return JsonSerializer.Deserialize(stream, TranscriptJson.Default.Transcript) is { } read && IsValid(read) ? read : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // It is made again.
            return null;
        }
    }

    // One that cannot be written, as in a project that is read-only, is there until Beutl is closed.
    public static void Write(string project, string key, Transcript transcript)
    {
        string? temporary = null;
        try
        {
            if (GetPath(project, key) is not { } path)
                return;
            string folder = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(folder);
            // A name that nobody can know, as a link of that name would have another file overwritten.
            string work = Path.Combine(folder, $"{key}.{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(work, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporary = work;
                JsonSerializer.Serialize(stream, transcript, TranscriptJson.Default.Transcript);
            }

            File.Move(work, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "A transcript could not be saved with its project");
            Delete(temporary);
        }
    }

    private static void Delete(string? path)
    {
        try
        {
            if (path != null)
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "The rest of an unsaved transcript could not be deleted");
        }
    }

    // In the order of time, as everything that reads it expects.
    private static bool IsValid(Transcript transcript)
    {
        if (transcript.Ranges.IsDefault || transcript.Words.IsDefault)
            return false;
        double last = double.NegativeInfinity;
        foreach (SpeechWord? word in transcript.Words)
        {
            if (word is not { Text.Length: > 0 } || word.Start < last || word.End < word.Start || !double.IsFinite(word.End))
                return false;
            last = word.Start;
        }

        last = double.NegativeInfinity;
        foreach (SpeechRange range in transcript.Ranges)
        {
            if (range.Start < last || range.End < range.Start || !double.IsFinite(range.End))
                return false;
            last = range.End;
        }

        return true;
    }
}
