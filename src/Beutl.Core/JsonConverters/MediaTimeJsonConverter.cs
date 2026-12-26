using System.Reactive.Disposables;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Beutl.Serialization;

namespace Beutl.JsonConverters;

// Files hold times as flick counts. A TimeSpan string, as earlier versions wrote and agent documents still use, reads
// rounded up to a flick, and on the frame grid of the project whose files are read. An agent writes a time as a number of
// seconds instead, which reads that way only while an agent's document is read (ReadNumbersAsSeconds), so that a file
// keeps its flick counts.
internal sealed class MediaTimeJsonConverter : JsonConverter<MediaTime>
{
    [ThreadStatic]
    private static int t_stringScopes;

    [ThreadStatic]
    private static bool t_numbersAreSeconds;

    // The frame rate of the project whose files are read. Async-local, as a scene reads its element files in parallel.
    private static readonly AsyncLocal<Rational?> s_frameGrid = new();

    internal static bool ReadsOnFrameGrid => s_frameGrid.Value is not null;

    // While a project's files are read, a time less than two ticks from one of its frames reads as that frame.
    internal static IDisposable ReadOnFrameGrid(Rational rate)
    {
        Rational? previous = s_frameGrid.Value;
        s_frameGrid.Value = rate;
        return Disposable.Create(() => s_frameGrid.Value = previous);
    }

    // Ticks from a file read as the frame of `rate` less than two ticks from them, or else rounded up to a flick.
    internal static MediaTime FromFileTicks(long ticks, Rational? rate) =>
        rate is { } grid && TryGetFrameNearTicks(ticks, grid, out MediaTime frame)
            ? frame
            : MediaTime.FromTicks(ticks, MidpointRounding.ToPositiveInfinity);

    // The frame of `rate` less than two ticks from the ticks, as a time from a file or typed as TimeSpan text snaps to.
    internal static bool TryGetFrameNearTicks(long ticks, Rational rate, out MediaTime frame)
    {
        if (!TryRoundToFrame(MediaTime.FromTicks(ticks, MidpointRounding.ToPositiveInfinity), rate, out frame))
            return false;

        long below = frame.ToTicks(MidpointRounding.ToNegativeInfinity);
        long above = frame.ToTicks(MidpointRounding.ToPositiveInfinity);
        return below == above ? Math.Abs(ticks - below) <= 1 : ticks >= below - 1 && ticks <= above + 1;
    }

    // Agent documents show times as TimeSpan strings; the scope is the thread's, so it must not span an await.
    internal static IDisposable WriteTimeSpanStrings()
    {
        t_stringScopes++;
        return Disposable.Create(static () => t_stringScopes--);
    }

    // Whether a JSON number, and a text that holds one, reads as seconds: while a document an agent wrote is read.
    internal static bool ReadsNumbersAsSeconds => t_numbersAreSeconds;

    // An agent writes a time as seconds, as a number or as a text that holds one, where a file holds a count of flicks, so
    // a document an agent wrote is read in this scope and nothing else is. The scope is the thread's, so it must not span
    // an await. A file read inside it is still read as flicks (ReadNumbersAsFlicks).
    internal static IDisposable ReadNumbersAsSeconds() => SetNumbersAreSeconds(true);

    // Files hold flicks whatever is read around them, such as a file an agent's document names.
    internal static IDisposable ReadNumbersAsFlicks() => SetNumbersAreSeconds(false);

    private static IDisposable SetNumbersAreSeconds(bool value)
    {
        bool previous = t_numbersAreSeconds;
        t_numbersAreSeconds = value;
        return Disposable.Create(previous, static previous => t_numbersAreSeconds = previous);
    }

    // A time less than two ticks from a frame, as a template's or a hand-written time can be, as that frame.
    internal static MediaTime SnapToFrame(MediaTime time, Rational rate)
    {
        return
            TryRoundToFrame(time, rate, out MediaTime frame)
            && Math.Abs(frame.Flicks - time.Flicks) < MediaTime.FromTicks(2, MidpointRounding.ToPositiveInfinity).Flicks
            ? frame
            : time;
    }

    // A time near the ends of the range of MediaTime has no frame within it.
    private static bool TryRoundToFrame(MediaTime time, Rational rate, out MediaTime frame)
    {
        try
        {
            frame = time.RoundToFrame(rate, MidpointRounding.AwayFromZero);
            return true;
        }
        catch (OverflowException)
        {
            frame = time;
            return false;
        }
    }

    // A length written as a TimeSpan string spans its ends on the tick grid, so ends that met in ticks still meet.
    internal static MediaTime LengthToWrite(MediaTime start, MediaTime length)
    {
        if (t_stringScopes == 0)
            return length;

        long ticks =
            (start + length).ToTicks(MidpointRounding.ToNegativeInfinity)
            - start.ToTicks(MidpointRounding.ToNegativeInfinity);
        return MediaTime.FromTicks(ticks, MidpointRounding.ToPositiveInfinity);
    }

    // Reverses LengthToWrite for a start and a length that were read from TimeSpan strings, or, in a document an agent
    // wrote, from numbers of seconds, so that both forms end in the same place.
    internal static MediaTime LengthRead(
        ICoreSerializationContext context,
        string startName,
        string lengthName,
        MediaTime start,
        MediaTime length
    )
    {
        if (
            context is not IJsonSerializationContext json
            || json.GetNode(startName) is not JsonValue startNode
            || !IsReadAsTicks(startNode)
            || json.GetNode(lengthName) is not JsonValue lengthNode
            || !IsReadAsTicks(lengthNode)
        )
        {
            return length;
        }

        long endTicks = ReadTicks(startNode) + ReadTicks(lengthNode);
        return FromFileTicks(endTicks, s_frameGrid.Value) - start;
    }

    // A string is a time in ticks; a number is one only in a document an agent wrote, as a file's number counts flicks.
    private static bool IsReadAsTicks(JsonValue node) =>
        node.GetValueKind() switch
        {
            JsonValueKind.String => true,
            JsonValueKind.Number => t_numbersAreSeconds,
            _ => false,
        };

    // The ticks of a time written as a string, which in a document an agent wrote may hold a number of seconds, as a
    // number there does.
    private static long ReadTicks(JsonValue node)
    {
        return
            t_numbersAreSeconds
            && AgentTime.TryReadSeconds(node, out double seconds)
            && AgentTime.TryFromSeconds(seconds, out TimeSpan time)
            ? time.Ticks
            : node.Deserialize<TimeSpan>().Ticks;
    }

    public override MediaTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (t_numbersAreSeconds)
            return ReadAgentTime(ref reader, options);

        if (reader.TokenType == JsonTokenType.Number)
            return new MediaTime(reader.GetInt64());

        TimeSpan value = JsonMetadataServices.TimeSpanConverter.Read(ref reader, typeof(TimeSpan), options);
        return FromFileTicks(value.Ticks, s_frameGrid.Value);
    }

    // A time an agent wrote: seconds, as a number or as a text, or a TimeSpan string, which reads as it does in a file.
    private static MediaTime ReadAgentTime(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        TimeSpan time;
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (!reader.TryGetDouble(out double seconds) || !AgentTime.TryFromSeconds(seconds, out time))
                throw NotATime(ReadNumberText(in reader));
        }
        else if (reader.TokenType == JsonTokenType.String)
        {
            string? text = reader.GetString();
            if (AgentTime.TryParseSeconds(text, out double seconds))
            {
                if (!AgentTime.TryFromSeconds(seconds, out time))
                    throw NotATime(text!);
            }
            else
            {
                try
                {
                    time = JsonMetadataServices.TimeSpanConverter.Read(ref reader, typeof(TimeSpan), options);
                }
                catch (FormatException)
                {
                    throw NotATime(text!);
                }
            }
        }
        else
        {
            time = JsonMetadataServices.TimeSpanConverter.Read(ref reader, typeof(TimeSpan), options);
        }

        return FromFileTicks(time.Ticks, s_frameGrid.Value);
    }

    private static JsonException NotATime(string text) => new($"'{text}' is not a time: write {AgentTime.Forms}.");

    private static string ReadNumberText(in Utf8JsonReader reader) =>
        reader.HasValueSequence
            ? Encoding.UTF8.GetString(reader.ValueSequence)
            : Encoding.UTF8.GetString(reader.ValueSpan);

    public override void Write(Utf8JsonWriter writer, MediaTime value, JsonSerializerOptions options)
    {
        if (t_stringScopes == 0)
        {
            writer.WriteNumberValue(value.Flicks);
            return;
        }

        var ticks = TimeSpan.FromTicks(value.ToTicks(MidpointRounding.ToNegativeInfinity));
        JsonMetadataServices.TimeSpanConverter.Write(writer, ticks, options);
    }
}
