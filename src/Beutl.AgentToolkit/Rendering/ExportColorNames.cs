using Beutl.FFmpegIpc;

namespace Beutl.AgentToolkit.Rendering;

// Maps the FFmpeg-style color names agents pass to the enums the settings use, and back to lower-case names.
internal static class ExportColorNames
{
    private static readonly Dictionary<string, FFColorPrimaries> s_primaries = CreateLookup<FFColorPrimaries>(
        ("unknown", FFColorPrimaries.UNSPECIFIED),
        ("smpte428_1", FFColorPrimaries.SMPTE428)
    );

    private static readonly Dictionary<string, FFColorTransfer> s_transfers = CreateLookup<FFColorTransfer>(
        ("unknown", FFColorTransfer.UNSPECIFIED),
        ("bt470m", FFColorTransfer.GAMMA22),
        ("bt470bg", FFColorTransfer.GAMMA28),
        ("bt1361e", FFColorTransfer.BT1361_ECG),
        ("bt1361", FFColorTransfer.BT1361_ECG),
        ("log100", FFColorTransfer.LOG),
        ("log316", FFColorTransfer.LOG_SQRT),
        ("bt2020_10bit", FFColorTransfer.BT2020_10),
        ("bt2020_12bit", FFColorTransfer.BT2020_12),
        ("smpte428_1", FFColorTransfer.SMPTE428)
    );

    private static readonly Dictionary<string, FFColorSpace> s_spaces = CreateLookup<FFColorSpace>(
        ("unknown", FFColorSpace.UNSPECIFIED),
        ("bt2020nc", FFColorSpace.BT2020_NCL),
        ("bt2020c", FFColorSpace.BT2020_CL),
        ("chroma-derived-nc", FFColorSpace.CHROMA_DERIVED_NCL),
        ("chroma-derived-c", FFColorSpace.CHROMA_DERIVED_CL)
    );

    private static readonly Dictionary<string, FFColorRange> s_ranges = CreateLookup<FFColorRange>(
        ("unknown", FFColorRange.UNSPECIFIED),
        ("tv", FFColorRange.MPEG),
        ("limited", FFColorRange.MPEG),
        ("pc", FFColorRange.JPEG),
        ("full", FFColorRange.JPEG)
    );

    public static string AcceptedPrimaries { get; } =
        "bt709, unspecified, unknown, bt470m, bt470bg, smpte170m, smpte240m, film, bt2020, smpte428, smpte428_1, "
        + "smpte431, smpte432, jedec-p22, ebu3213";

    public static string AcceptedTransfers { get; } =
        "bt709, unspecified, unknown, gamma22, bt470m, gamma28, bt470bg, smpte170m, smpte240m, linear, log, log100, "
        + "log_sqrt, log316, iec61966-2-4, bt1361e, bt1361, iec61966-2-1, bt2020-10, bt2020-10bit, bt2020-12, "
        + "bt2020-12bit, smpte2084, smpte428, smpte428_1, arib-std-b67";

    public static string AcceptedSpaces { get; } =
        "rgb, bt709, unspecified, unknown, fcc, bt470bg, smpte170m, smpte240m, ycgco, ycocg, bt2020nc, bt2020ncl, "
        + "bt2020c, bt2020_cl, smpte2085, chroma-derived-nc, chroma-derived-c, ictcp, ipt-c2, ycgco-re, ycgco-ro";

    public static string AcceptedRanges { get; } = "unspecified, unknown, mpeg, tv, limited, jpeg, pc, full";

    public static bool TryParsePrimaries(string? name, out FFColorPrimaries value) =>
        TryParse(s_primaries, name, out value);

    public static bool TryParseTransfer(string? name, out FFColorTransfer value) =>
        TryParse(s_transfers, name, out value);

    public static bool TryParseSpace(string? name, out FFColorSpace value) => TryParse(s_spaces, name, out value);

    public static bool TryParseRange(string? name, out FFColorRange value) => TryParse(s_ranges, name, out value);

    public static string ToFfmpegName(FFColorPrimaries value) =>
        value switch
        {
            FFColorPrimaries.BT709 => "bt709",
            FFColorPrimaries.UNSPECIFIED => "unspecified",
            FFColorPrimaries.BT470M => "bt470m",
            FFColorPrimaries.BT470BG => "bt470bg",
            FFColorPrimaries.SMPTE170M => "smpte170m",
            FFColorPrimaries.SMPTE240M => "smpte240m",
            FFColorPrimaries.FILM => "film",
            FFColorPrimaries.BT2020 => "bt2020",
            FFColorPrimaries.SMPTE428 => "smpte428",
            FFColorPrimaries.SMPTE431 => "smpte431",
            FFColorPrimaries.SMPTE432 => "smpte432",
            FFColorPrimaries.EBU3213 => "ebu3213",
            _ => value.ToString().ToLowerInvariant(),
        };

    public static string ToFfmpegName(FFColorTransfer value) =>
        value switch
        {
            FFColorTransfer.BT709 => "bt709",
            FFColorTransfer.UNSPECIFIED => "unspecified",
            FFColorTransfer.GAMMA22 => "gamma22",
            FFColorTransfer.GAMMA28 => "gamma28",
            FFColorTransfer.SMPTE170M => "smpte170m",
            FFColorTransfer.SMPTE240M => "smpte240m",
            FFColorTransfer.LINEAR => "linear",
            FFColorTransfer.LOG => "log",
            FFColorTransfer.LOG_SQRT => "log_sqrt",
            FFColorTransfer.IEC61966_2_4 => "iec61966-2-4",
            FFColorTransfer.BT1361_ECG => "bt1361e",
            FFColorTransfer.IEC61966_2_1 => "iec61966-2-1",
            FFColorTransfer.BT2020_10 => "bt2020-10",
            FFColorTransfer.BT2020_12 => "bt2020-12",
            FFColorTransfer.SMPTE2084 => "smpte2084",
            FFColorTransfer.SMPTE428 => "smpte428",
            FFColorTransfer.ARIB_STD_B67 => "arib-std-b67",
            _ => value.ToString().ToLowerInvariant(),
        };

    public static string ToFfmpegName(FFColorSpace value) =>
        value switch
        {
            FFColorSpace.RGB => "rgb",
            FFColorSpace.BT709 => "bt709",
            FFColorSpace.UNSPECIFIED => "unspecified",
            FFColorSpace.FCC => "fcc",
            FFColorSpace.BT470BG => "bt470bg",
            FFColorSpace.SMPTE170M => "smpte170m",
            FFColorSpace.SMPTE240M => "smpte240m",
            FFColorSpace.YCGCO => "ycgco",
            FFColorSpace.BT2020_NCL => "bt2020nc",
            FFColorSpace.BT2020_CL => "bt2020c",
            FFColorSpace.SMPTE2085 => "smpte2085",
            FFColorSpace.CHROMA_DERIVED_NCL => "chroma-derived-nc",
            FFColorSpace.CHROMA_DERIVED_CL => "chroma-derived-c",
            FFColorSpace.ICTCP => "ictcp",
            FFColorSpace.IPT_C2 => "ipt-c2",
            FFColorSpace.YCGCO_RE => "ycgco-re",
            FFColorSpace.YCGCO_RO => "ycgco-ro",
            _ => value.ToString().ToLowerInvariant(),
        };

    public static string ToFfmpegName(FFColorRange value) =>
        value switch
        {
            FFColorRange.UNSPECIFIED => "unspecified",
            FFColorRange.MPEG => "mpeg",
            FFColorRange.JPEG => "jpeg",
            _ => value.ToString().ToLowerInvariant(),
        };

    private static Dictionary<string, T> CreateLookup<T>(params (string Alias, T Value)[] aliases)
        where T : struct, Enum
    {
        var lookup = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (string name in Enum.GetNames<T>())
        {
            lookup[Normalize(name)] = Enum.Parse<T>(name);
        }

        foreach ((string alias, T value) in aliases)
        {
            lookup[Normalize(alias)] = value;
        }

        return lookup;
    }

    private static bool TryParse<T>(Dictionary<string, T> lookup, string? name, out T value)
        where T : struct, Enum
    {
        value = default;
        return !string.IsNullOrWhiteSpace(name) && lookup.TryGetValue(Normalize(name.Trim()), out value);
    }

    private static string Normalize(string name) =>
        name.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
}
