using Avalonia.Media;
using Beutl.Controls.Styling;
using Beutl.Editor.Components.Helpers;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class WaveformColorTests
{
    // Of an element's color only a tint is left behind its waveform, on the ground of the theme.
    private static readonly Color s_darkGround = Color.Parse("#0E0E0F");
    private static readonly Color s_lightGround = Color.Parse("#F3F3F3");

    [TestCase("#CEDF7A", "#CEDF7A")]
    [TestCase("#77D383", "#77D383")]
    public void ALightColorStaysAsItIsOnTheDarkTheme(string color, string expected)
        => Assert.That(ColorGenerator.GetWaveformColor(Color.Parse(color), isLightTheme: false), Is.EqualTo(Color.Parse(expected)));

    [Test]
    public void AWaveformStandsOutFromItsGround(
        [Values("#CEDF7A", "#77D383", "#A062D7", "#000000", "#FFFFFF", "#101060", "#FFFF00", "#FF0000", "#808080")] string color,
        [Values] bool isLightTheme)
    {
        Color element = Color.Parse(color);
        Color ground = isLightTheme ? s_lightGround : s_darkGround;
        Color body = Color.FromRgb(Tint(ground.R, element.R), Tint(ground.G, element.G), Tint(ground.B, element.B));

        double contrast = GetContrast(ColorGenerator.GetWaveformColor(element, isLightTheme), body);

        Assert.That(contrast, Is.GreaterThan(2.4));

        static byte Tint(byte ground, byte color) => (byte)Math.Round(ground + ((color - ground) * 0.24));
    }

    private static double GetContrast(Color a, Color b)
    {
        double x = AccentResolution.RelativeLuminance(a) + 0.05;
        double y = AccentResolution.RelativeLuminance(b) + 0.05;
        return Math.Max(x, y) / Math.Min(x, y);
    }
}
