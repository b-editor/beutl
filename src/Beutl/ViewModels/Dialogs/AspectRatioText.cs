using System.Globalization;

namespace Beutl.ViewModels.Dialogs;

// The shape of a frame as people name it, such as 16:9 for 1920 x 1080.
internal static class AspectRatioText
{
    // Shapes known by a name their exact ratio does not reduce to; 2560 x 1080 is sold as 21:9 too.
    private static readonly (string Text, double Ratio)[] s_named =
    [
        ("16:9", 16d / 9), ("9:16", 9d / 16),
        ("21:9", 7d / 3), ("9:21", 3d / 7),
        ("21:9", 64d / 27), ("9:21", 27d / 64),
    ];

    public static string Format(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return string.Empty;

        double ratio = (double)width / height;
        foreach ((string text, double named) in s_named)
        {
            if (Math.Abs(named - ratio) / named < 0.01)
                return text;
        }

        int divisor = GreatestCommonDivisor(width, height);
        int w = width / divisor;
        int h = height / divisor;
        return w <= 64 && h <= 64
            ? $"{w}:{h}"
            : ratio.ToString("0.00", CultureInfo.InvariantCulture) + ":1";
    }

    private static int GreatestCommonDivisor(int a, int b)
    {
        while (b != 0)
            (a, b) = (b, a % b);

        return a;
    }
}
