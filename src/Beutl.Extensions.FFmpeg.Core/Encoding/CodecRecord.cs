#if BEUTL_FFMPEG_WORKER
namespace Beutl.FFmpegWorker.Encoding;
#else
namespace Beutl.Extensions.FFmpeg.Encoding;
#endif

public class CodecRecord(string name, string longName) : IEquatable<CodecRecord?>
{
    public static readonly CodecRecord Default = new("Default", "Default");

    public string Name => name;

    public string LongName => longName;

    // The codec of that name, or the default one when FFmpeg does not have it. Without FFmpeg nothing is known of any codec. The name
    // stays then, for another computer that exports and for when FFmpeg is there.
    public static CodecRecord Find(IEnumerable<object> choices, string name)
    {
        CodecRecord[] codecs = [.. choices.OfType<CodecRecord>()];
        return codecs.FirstOrDefault(codec => codec.Name == name)
               ?? (codecs.All(Default.Equals) ? new CodecRecord(name, name) : Default);
    }

    public override bool Equals(object? obj)
    {
        return obj is CodecRecord codec && Equals(codec);
    }

    public override int GetHashCode()
    {
        return Name.GetHashCode();
    }

    public bool Equals(CodecRecord? other)
    {
        return other?.Name == Name;
    }

    public override string ToString() => LongName;
}
