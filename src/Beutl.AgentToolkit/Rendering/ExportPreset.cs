using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Models;

namespace Beutl.AgentToolkit.Rendering;

/// <summary>A preset that the user saved in the export panel.</summary>
public sealed class ExportPreset
{
    internal ExportPreset(string name, JsonObject settings)
    {
        Name = name;
        Settings = settings;
        AppliesFrameSizeAndRates = Read(ExportPresetFormat.AppliesFrameSizeAndRates, false);
        AppliesSampleRate = AppliesFrameSizeAndRates || Read(ExportPresetFormat.AppliesSampleRate, false);
    }

    public string Name { get; }

    // As the panel writes them. Never changed.
    internal JsonObject Settings { get; }

    // The type of the encoder, or null when the preset leaves it open.
    internal string? Encoder => Read<string?>(ExportPresetFormat.Encoder, null);

    internal string? FileExtension => Read<string?>(ExportPresetFormat.FileExtension, null);

    internal bool AppliesFrameSizeAndRates { get; }

    internal bool AppliesSampleRate { get; }

    // Null where the scene decides.
    internal PixelSize? Size => AppliesFrameSizeAndRates && PixelSize.TryParse(ReadOf(Video, nameof(VideoEncoderSettings.DestinationSize), ""), out PixelSize size)
        && size is { Width: > 0, Height: > 0 } ? size : null;

    internal Rational? FrameRate => AppliesFrameSizeAndRates
        && Rational.TryParse(ReadOf(Video, nameof(VideoEncoderSettings.FrameRate), ""), CultureInfo.InvariantCulture, out Rational rate) ? rate : null;

    internal int? SampleRate => AppliesSampleRate && ReadOf(Audio, nameof(AudioEncoderSettings.SampleRate), 0) is > 0 and var rate ? rate : null;

    internal int Supersampling => Math.Max(1, Read(ExportPresetFormat.Supersampling, 1));

    internal FrameFitMode FrameFit => Enum.TryParse(Read(ExportPresetFormat.FrameFit, ""), out FrameFitMode mode) ? mode : FrameFitMode.Letterbox;

    internal LoudnessTarget? Loudness
    {
        get
        {
            if (Read(ExportPresetFormat.Loudness, double.NaN) is var lufs && !LoudnessTarget.IsLoudness(lufs)) return null;

            double limit = Read(ExportPresetFormat.PeakLimit, LoudnessTarget.DefaultPeakLimitDb);
            return new LoudnessTarget(lufs, LoudnessTarget.IsPeakLimit(limit) ? limit : LoudnessTarget.DefaultPeakLimitDb);
        }
    }

    private JsonObject? Video => Settings[ExportPresetFormat.Video] as JsonObject;

    private JsonObject? Audio => Settings[ExportPresetFormat.Audio] as JsonObject;

    // As the panel does it: the size, the rates and the channels stay those of the scene unless the preset says that it sets them.
    internal void ApplyTo(EncodingController controller)
    {
        if (Video is { } video)
            EncoderSettingsJson.PopulateVideoPreset(controller.VideoSettings, (JsonObject)video.DeepClone(), AppliesFrameSizeAndRates);

        if (Audio is not { } audio) return;

        // The settings of the preset are scaled to the channels that are set.
        if (Read(ExportPresetFormat.AppliesChannels, false) && ReadOf(audio, nameof(AudioEncoderSettings.Channels), 0) is > 0 and var channels)
            controller.AudioSettings.Channels.Value = channels;
        EncoderSettingsJson.PopulateAudioPreset(controller.AudioSettings, (JsonObject)audio.DeepClone(), AppliesSampleRate);
    }

    private T Read<T>(string name, T missing) => ReadOf(Settings, name, missing);

    private static T ReadOf<T>(JsonObject? json, string name, T missing)
        => json is not null && json.TryGetPropertyValueAsJsonValue(name, out T? value) ? value : missing;
}
