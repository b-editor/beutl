using System.Text.Json.Nodes;

namespace Beutl.Models;

/// <summary>
/// The names in a preset of the export panel, for the panel and for exports that use a preset without it. The settings of an
/// output have the same names, apart from those that say what a preset applies.
/// </summary>
internal static class ExportPresetFormat
{
    public const string Encoder = "SelectedEncoder";
    public const string Video = "VideoSettings";
    public const string Audio = "AudioSettings";
    public const string Supersampling = "SupersampleFactor";
    public const string FrameFit = "FrameFit";
    public const string Loudness = "Loudness";
    public const string PeakLimit = "PeakLimit";

    // The ending of the files that the preset is for.
    public const string FileExtension = "FileExtension";

    // Set when the preset decides the size, the frame rate and the sample rate, which go by the scene otherwise.
    public const string AppliesFrameSizeAndRates = "AppliesFrameSizeAndRates";
    public const string AppliesSampleRate = "AppliesSampleRate";
    public const string AppliesChannels = "AppliesChannels";

    // The members of an entry in the file of the presets.
    public const string EntryExtension = "Extension";
    public const string EntrySettings = "Json";
    public const string EntryName = "Name";
    public const string EntryKey = "PresetKey";

    // What presets are for: scenes. A host without the editor does not know the type.
    public const string SceneOutput = "[Beutl].Services.PrimitiveImpls:SceneOutputExtension";

    // The FFmpeg encoder of the editor, whose settings are those of the one that needs no editor.
    public const string FFmpegEncoder = "[Beutl.Extensions.FFmpeg].Encoding:FFmpegControlledEncodingExtension";

    // The presets that earlier versions of Beutl made, beside those with a key. The purposes of the export panel and the color
    // among its details say the same, so they are kept in the file for those versions and not offered.
    private static readonly string[] s_formerDefaults = ["High Quality", "Medium Quality", "Low Quality", "HDR10 (PQ)", "HLG"];

    /// <summary>Whether an earlier version of Beutl made the preset, and not the user, who may give the same names.</summary>
    public static bool IsBuiltIn(string name, string? key, JsonObject settings)
        => key is not null || (s_formerDefaults.Contains(name) && !settings.ContainsKey(FileExtension));
}
