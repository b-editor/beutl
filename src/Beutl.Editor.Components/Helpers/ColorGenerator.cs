using System.Numerics;

using Avalonia.Media;
using Beutl.Controls.Styling;

namespace Beutl.Editor.Components.Helpers;

public static class ColorGenerator
{
    // https://github.com/google/skia/blob/0d39172f35d259b6ab888974177bc4e6d839d44c/src/effects/SkHighContrastFilter.cpp
    // At full contrast the filter's inverted lightness saturates to white or black, so only the luminance byte decides.
    public static Color GetTextColor(Color color)
    {
        float grayscale = Vector3.Dot(
            new(0.2126f, 0.7152f, 0.0722f),
            new Vector3(color.R / 255f, color.G / 255f, color.B / 255f));
        return (byte)(grayscale * 255) < 128 ? Colors.White : Colors.Black;
    }

    // An element's color for its waveform, which is drawn on a ground with only a tint of that color. A light color is
    // darkened for the light theme, and a dark one lightened for the dark theme, until it stands out.
    internal static Color GetWaveformColor(Color color, bool isLightTheme)
    {
        const double Step = 0.1;
        Color end = isLightTheme ? Colors.Black : Colors.White;
        for (double part = isLightTheme ? 0.38 : 0; part < 1; part += Step)
        {
            Color mixed = Mix(color, end, part);
            double luminance = AccentResolution.RelativeLuminance(mixed);
            if (isLightTheme ? luminance <= 0.25 : luminance >= 0.18) return mixed;
        }

        return end;
    }

    private static Color Mix(Color from, Color to, double part)
    {
        byte Channel(byte a, byte b) => (byte)Math.Round(a + ((b - a) * part));
        return Color.FromRgb(Channel(from.R, to.R), Channel(from.G, to.G), Channel(from.B, to.B));
    }
}
