namespace Beutl.Media;

/// <summary>
/// A single OpenType feature setting, such as <c>tnum=1</c> (tabular figures) or <c>liga=0</c> (no ligatures).
/// </summary>
/// <remarks>
/// This is the parsed form of a CSS <c>font-feature-settings</c>-style entry; see
/// <see cref="OpenTypeFeatureSettings.Parse(string?)"/>. A <see cref="Value"/> of 1 enables the feature and 0
/// disables it, matching HarfBuzz directly.
/// </remarks>
public readonly record struct OpenTypeFeature(string Tag, uint Value)
{
    public override string ToString() => $"{Tag}={Value}";
}
