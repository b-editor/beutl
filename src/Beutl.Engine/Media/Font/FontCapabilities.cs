using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Media;

// An axis of a variable font. Default is where text stands on it that sets nothing. Name is the font's own.
internal readonly record struct FontAxis(string Tag, string? Name, float Minimum, float Default, float Maximum, bool IsHidden);

// A feature of a font. Name is the font's own, which only stylistic sets and character variants can have.
internal readonly record struct FontFeatureInfo(string Tag, string? Name);

// What a font has to choose from: its axes, the weight included, and those OpenType features that are a choice.
internal sealed record FontCapabilities(ImmutableArray<FontAxis> Axes, ImmutableArray<FontFeatureInfo> Features)
{
    public static readonly FontCapabilities None = new([], []);

    // What a script needs to be written at all, and what shaping sets by the direction of the text or the letters around.
    private static readonly FrozenSet<string> s_requiredFeatures = FrozenSet.Create(StringComparer.Ordinal,
        "aalt", "abvf", "abvm", "abvs", "akhn", "blwf", "blwm", "blws", "ccmp", "cfar", "chws", "cjct", "curs", "dist", "dnom",
        "dtls", "fin2", "fin3", "fina", "flac", "half", "haln", "init", "isol", "ljmo", "locl", "ltra", "ltrm", "mark", "med2",
        "medi", "mkmk", "nukt", "numr", "opbd", "lfbd", "rtbd", "pref", "pres", "pstf", "psts", "rand", "rclt", "rkrf", "rlig",
        "rphf", "rtla", "rtlm", "rvrn", "size", "ssty", "stch", "tjmo", "valt", "vatu", "vchw", "vert", "vjmo", "vrt2", "vrtr");

    private static readonly ILogger s_logger = Log.CreateLogger<FontCapabilities>();

    // Reading the tables of a font takes milliseconds, and an editor asks as often as the playhead moves.
    private static readonly ConditionalWeakTable<SKTypeface, Tuple<CultureInfo, FontCapabilities>> s_read = new();

    // The axis of the weight, unless the font measures it on a scale of its own, as those from before OpenType do.
    public FontAxis? Weight
        => Axes.Where(axis => axis.Tag == OpenTypeTag.Weight && axis.Maximum > 100).Cast<FontAxis?>().FirstOrDefault();

    // The names are in the language of the user.
    public static FontCapabilities Of(SKTypeface typeface)
    {
        CultureInfo culture = CultureInfo.CurrentUICulture;
        if (s_read.TryGetValue(typeface, out Tuple<CultureInfo, FontCapabilities>? read) && read.Item1.Equals(culture)) return read.Item2;

        FontCapabilities capabilities = Read(typeface);
        s_read.AddOrUpdate(typeface, Tuple.Create(culture, capabilities));
        return capabilities;
    }

    private static FontCapabilities Read(SKTypeface typeface)
    {
        try
        {
            var names = new Lazy<ILookup<KnownNameIds, FontNameRecord>>(() => ReadNames(typeface));
            return new FontCapabilities(ReadAxes(typeface, names), ReadFeatures(typeface, names));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or IndexOutOfRangeException)
        {
            s_logger.LogWarning(ex, "Failed to read what the font {FontFamily} has to choose from.", typeface.FamilyName);
            return None;
        }
    }

    private static ImmutableArray<FontAxis> ReadAxes(SKTypeface typeface, Lazy<ILookup<KnownNameIds, FontNameRecord>> names)
    {
        SKFontVariationAxis[] axes = typeface.VariationDesignParameters;
        if (axes.Length == 0) return [];

        SKFontVariationPositionCoordinate[] position = typeface.VariationDesignPosition;
        Dictionary<string, KnownNameIds> nameIds = ReadAxisNameIds(ReadTable(typeface, "fvar"));
        return
        [
            .. axes.Select(axis =>
            {
                string tag = axis.Tag.ToString();
                int index = Array.FindIndex(position, coordinate => coordinate.Axis.Equals(axis.Tag));
                return new FontAxis(tag, nameIds.TryGetValue(tag, out KnownNameIds id) ? Localize(names.Value[id]) : null,
                    axis.Min, index < 0 ? axis.Default : position[index].Value, axis.Max, axis.IsHidden);
            }),
        ];
    }

    private static Dictionary<string, KnownNameIds> ReadAxisNameIds(ReadOnlySpan<byte> fvar)
    {
        var ids = new Dictionary<string, KnownNameIds>();
        if (fvar.IsEmpty) return ids;

        int offset = ReadUInt16(fvar, 4);
        int count = ReadUInt16(fvar, 8);
        int size = ReadUInt16(fvar, 10);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> axis = fvar.Slice(offset + i * size, 20);
            ids.TryAdd(ReadTag(axis), (KnownNameIds)ReadUInt16(axis, 18));
        }

        return ids;
    }

    // Substitutions and positions have a list of features each, with an entry for every script that has a feature.
    private static ImmutableArray<FontFeatureInfo> ReadFeatures(SKTypeface typeface, Lazy<ILookup<KnownNameIds, FontNameRecord>> names)
    {
        var features = new SortedDictionary<string, FontFeatureInfo>(StringComparer.Ordinal);
        foreach (string table in (ReadOnlySpan<string>)["GSUB", "GPOS"])
        {
            ReadOnlySpan<byte> data = ReadTable(typeface, table);
            if (data.IsEmpty) continue;

            ReadOnlySpan<byte> list = data[ReadUInt16(data, 6)..];
            int count = ReadUInt16(list, 0);
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> record = list.Slice(2 + i * 6, 6);
                string tag = ReadTag(record);
                if (s_requiredFeatures.Contains(tag) || features.ContainsKey(tag)) continue;

                features.Add(tag, new FontFeatureInfo(tag, ReadFeatureName(tag, list[ReadUInt16(record, 4)..], names)));
            }
        }

        return [.. features.Values];
    }

    // Stylistic sets (ss01 to ss20) and character variants (cv01 to cv99) can name themselves; both keep the name after a number.
    private static string? ReadFeatureName(string tag, ReadOnlySpan<byte> feature, Lazy<ILookup<KnownNameIds, FontNameRecord>> names)
    {
        if (!tag.StartsWith("ss", StringComparison.Ordinal) && !tag.StartsWith("cv", StringComparison.Ordinal)) return null;
        if (!char.IsAsciiDigit(tag[2]) || !char.IsAsciiDigit(tag[3])) return null;

        int parameters = ReadUInt16(feature, 0);
        return parameters == 0 ? null : Localize(names.Value[(KnownNameIds)ReadUInt16(feature, parameters + 2)]);
    }

    private static ILookup<KnownNameIds, FontNameRecord> ReadNames(SKTypeface typeface)
    {
        byte[] data = ReadTable(typeface, "name");
        List<FontNameRecord> records = data.Length == 0 ? [] : FontName.ReadRecords(new MemoryStream(data, writable: false));
        return records.ToLookup(record => record.NameId);
    }

    private static string? Localize(IEnumerable<FontNameRecord> names)
        => FontName.Localize([.. names], CultureInfo.CurrentUICulture) is { Length: > 0 } name ? name : null;

    private static byte[] ReadTable(SKTypeface typeface, string tag)
        => typeface.TryGetTableData(BinaryPrimitives.ReadUInt32BigEndian(System.Text.Encoding.ASCII.GetBytes(tag)), out byte[]? data) ? data : [];

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);

    private static string ReadTag(ReadOnlySpan<byte> data) => System.Text.Encoding.ASCII.GetString(data[..4]);
}
