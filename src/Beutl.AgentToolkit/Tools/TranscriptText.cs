using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.ProjectSystem;
using Beutl.Speech;
using Beutl.Speech.Editing;

namespace Beutl.AgentToolkit.Tools;

// The text of a scene with a name for each word. A word is named by its recording and its place in it, and the name of a recording comes from its
// words: a name stays the same through cuts, and one from before a correction names nothing.
internal sealed class TranscriptText
{
    private const int NameLength = 4;
    private readonly Dictionary<string, (string Name, Transcript Transcript)> _recordings = [];
    private readonly Dictionary<(string Media, SpeechWord Word), int> _numbers = [];

    public TranscriptText(Scene scene, Func<string, Transcript?> find, IReadOnlySet<int>? layers = null)
    {
        // Each one is asked for once, as more of it can be written down meanwhile.
        var known = new Dictionary<string, Transcript?>();
        Timeline = SpeechTimeline.Create(scene, media => known.TryGetValue(media, out Transcript? transcript) ? transcript : known[media] = find(media), layers);
        foreach ((string media, Transcript? transcript) in known)
        {
            if (transcript is not { Ranges.Length: > 0 })
                continue;
            _recordings[media] = (CreateName(media, transcript), transcript);
            for (int i = 0; i < transcript.Words.Length; i++)
                _numbers.TryAdd((media, transcript.Words[i]), i);
        }
    }

    public SpeechTimeline Timeline { get; }

    public IEnumerable<(string Media, string Name, Transcript Transcript)> Recordings
        => _recordings.Select(static pair => (pair.Key, pair.Value.Name, pair.Value.Transcript));

    // "[12]Um, [13]today": ~ after the number is a filler word, x one that is cut. Without numbers only what is in the scene.
    public string Write(TranscriptParagraph paragraph, bool hasNumbers)
    {
        var text = new StringBuilder();
        foreach (TranscriptItem item in paragraph.Items)
        {
            if (item.IsCut && (!hasNumbers || item.IsSilence))
                continue;
            if (item.Word is not { } word)
            {
                if (hasNumbers)
                    text.Append(CultureInfo.InvariantCulture, $"({item.MediaEnd - item.MediaStart:0.0}s) ");
                continue;
            }

            if (hasNumbers)
                text.Append('[').Append(_numbers[(item.Clip.Media, word)]).Append(item.IsCut ? "x" : item.IsFiller ? "~" : "").Append(']');
            text.Append(word.Text);
        }

        return text.ToString().TrimEnd();
    }

    public string GetName(TranscriptParagraph paragraph) => _recordings[paragraph.Items[0].Clip.Media].Name;

    // The items that "k7d2:12" or "k7d2:12-15" names, with the silences between them, in every place that plays them.
    public TranscriptItem[] Find(string words)
    {
        string[] parts = words.Trim().Split(':');
        string[] ends = parts.Length == 2 ? parts[1].Split('-') : [];
        if (ends.Length is 0 or > 2 || !int.TryParse(ends[0], NumberStyles.None, CultureInfo.InvariantCulture, out int first)
            || !int.TryParse(ends[^1], NumberStyles.None, CultureInfo.InvariantCulture, out int last))
        {
            throw ReconcileException.Rejected("Name words as read_transcript does, such as \"k7d2:12\" or \"k7d2:12-15\".", words);
        }

        (string? media, _, Transcript transcript) = Recordings.FirstOrDefault(recording => recording.Name == parts[0]);
        if (media == null)
        {
            throw ReconcileException.Rejected(
                $"No recording in the scene is named '{parts[0]}' now. The name changes when its words are corrected or transcribed again.", words,
                "Call read_transcript for the present names.");
        }

        if (first > last || last >= transcript.Words.Length)
            throw ReconcileException.Rejected($"The recording '{parts[0]}' has the words 0 to {transcript.Words.Length - 1}.", words);
        (double start, double end) = (transcript.Words[first].Start, transcript.Words[last].End);
        TranscriptItem[] items =
        [
            .. Timeline.Items.Where(item => item.Clip.Media == media && (item.MediaStart + item.MediaEnd) / 2 is var middle && middle >= start && middle <= end),
        ];
        return items.Length > 0 ? items : throw ReconcileException.Rejected("No element in the scene plays these words now.", words);
    }

    private static string CreateName(string media, Transcript transcript)
    {
        var words = new StringBuilder(Path.GetFileName(media));
        foreach (SpeechWord word in transcript.Words)
            words.Append(CultureInfo.InvariantCulture, $"|{word.Start}|{word.Text}");
        // Letters and digits that no one takes for each other.
        const string Letters = "abcdefghjkmnpqrstuvwxyz23456789";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(words.ToString()));
        return string.Concat(hash.Take(NameLength).Select(static value => Letters[value % Letters.Length]));
    }
}
