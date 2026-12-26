using Beutl.Media;
using FFmpeg.AutoGen.Abstractions;

namespace Beutl.FFmpegWorker.Encoding;

internal static class H264Level
{
    // H.264 Annex A, Table A-1, in ascending level order.
    private static readonly (string Name, string Idc, int MaxFS, int MaxMBPS)[] s_limits =
    [
        ("1.0", "10", 99, 1_485),
        ("1b", "9", 99, 1_485),
        ("1.1", "11", 396, 3_000),
        ("1.2", "12", 396, 6_000),
        ("1.3", "13", 396, 11_880),
        ("2.0", "20", 396, 11_880),
        ("2.1", "21", 792, 19_800),
        ("2.2", "22", 1_620, 20_250),
        ("3.0", "30", 1_620, 40_500),
        ("3.1", "31", 3_600, 108_000),
        ("3.2", "32", 5_120, 216_000),
        ("4.0", "40", 8_192, 245_760),
        ("4.1", "41", 8_192, 245_760),
        ("4.2", "42", 8_704, 522_240),
        ("5.0", "50", 22_080, 589_824),
        ("5.1", "51", 36_864, 983_040),
        ("5.2", "52", 36_864, 2_073_600),
        ("6.0", "60", 139_264, 4_177_920),
        ("6.1", "61", 139_264, 8_355_840),
        ("6.2", "62", 139_264, 16_711_680),
    ];

    internal static string? RaiseIfNeeded(
        AVCodecID codec,
        KeyValuePair<string, string>[] options,
        PixelSize size,
        Rational frameRate
    )
    {
        if (
            codec != AVCodecID.AV_CODEC_ID_H264
            || size.Width <= 0
            || size.Height <= 0
            || frameRate.Numerator <= 0
            || frameRate.Denominator <= 0
        )
        {
            return null;
        }

        int optionIndex = Array.FindIndex(options, option => option.Key == "level");
        if (optionIndex < 0)
            return null;

        string requested = options[optionIndex].Value.Trim();
        string dotted = requested.Length == 1 ? requested + ".0" : requested;
        int levelIndex = Array.FindIndex(s_limits, level => level.Name == dotted || level.Idc == requested);
        // Leave the encoder to interpret auto and any encoder-specific values.
        if (levelIndex < 0)
            return null;

        long columns = (size.Width + 15L) / 16;
        long rows = (size.Height + 15L) / 16;
        long macroblocks = columns * rows;
        Int128 rateNumerator = (Int128)macroblocks * frameRate.Numerator;

        for (int i = levelIndex; i < s_limits.Length; i++)
        {
            var level = s_limits[i];
            if (
                macroblocks > level.MaxFS
                || columns * columns > 8L * level.MaxFS
                || rows * rows > 8L * level.MaxFS
                || rateNumerator > (Int128)level.MaxMBPS * frameRate.Denominator
            )
            {
                continue;
            }

            if (i == levelIndex)
                return null;

            string raised = s_limits[levelIndex].Idc == requested ? level.Idc : level.Name;
            options[optionIndex] = KeyValuePair.Create("level", raised);
            return $"Raised H.264 level from {requested} to {raised} for {size.Width}x{size.Height} at {frameRate} fps.";
        }

        throw new InvalidOperationException($"No H.264 level supports {size.Width}x{size.Height} at {frameRate} fps.");
    }
}
