using System.Text.Json.Nodes;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

public static class EncoderSettingsJson
{
    public static JsonObject? Serialize(MediaEncoderSettings? settings)
    {
        return settings == null ? null : CoreSerializer.SerializeToJsonObject(settings);
    }

    public static void Populate(MediaEncoderSettings? settings, JsonObject json)
    {
        if (settings == null)
            return;

        CoreSerializer.PopulateFromJsonObject(settings, settings.GetType(), json);
    }

    public static void CopyTo(MediaEncoderSettings? source, MediaEncoderSettings? destination)
    {
        if (source == null || destination == null)
            return;

        Populate(destination, CoreSerializer.SerializeToJsonObject(source));
    }

    /// <summary>Applies a preset to <paramref name="settings"/>, keeping their source size.</summary>
    /// <param name="settings">The settings to apply the preset to.</param>
    /// <param name="json">The preset's video settings.</param>
    /// <param name="appliesFrameSizeAndRate">
    /// Whether the preset sets the output size and the frame rate, as a platform preset named after them does. When
    /// it does not, or when the preset fails to apply, both stay as they are. The source size always does, because
    /// it is the scene's frame size.
    /// </param>
    public static void PopulateVideoPreset(VideoEncoderSettings settings, JsonObject json, bool appliesFrameSizeAndRate)
    {
        PixelSize sourceSize = settings.SourceSize.Value;
        PixelSize destinationSize = settings.DestinationSize.Value;
        Rational frameRate = settings.FrameRate.Value;
        bool applied = false;

        try
        {
            Populate(settings, json);
            applied = true;
        }
        finally
        {
            settings.SourceSize.Value = sourceSize;
            if (!appliesFrameSizeAndRate || !applied)
            {
                settings.DestinationSize.Value = destinationSize;
                settings.FrameRate.Value = frameRate;
            }
        }
    }

    /// <summary>Applies a preset to <paramref name="settings"/>, preserving the output channel count.</summary>
    /// <param name="settings">The settings to apply the preset to.</param>
    /// <param name="json">The preset's audio settings.</param>
    /// <param name="appliesSampleRate">
    /// Whether the preset sets the sample rate, as a platform preset does. When it does not, or when the preset fails
    /// to apply, the sample rate stays as it is.
    /// </param>
    public static void PopulateAudioPreset(AudioEncoderSettings settings, JsonObject json, bool appliesSampleRate)
    {
        int sampleRate = settings.SampleRate.Value;
        int channels = settings.Channels.Value;
        bool applied = false;

        try
        {
            Populate(settings, json);
            // Populate first so the helper scales the preset's bitrate from its own channels, once.
            // A partial preset without a bitrate must not rescale the output's existing bitrate.
            if (
                json.ContainsKey(nameof(AudioEncoderSettings.Channels))
                && json.ContainsKey(nameof(AudioEncoderSettings.Bitrate))
            )
                settings.SetChannels(channels);
            applied = true;
        }
        finally
        {
            settings.Channels.Value = channels;
            if (!appliesSampleRate || !applied)
                settings.SampleRate.Value = sampleRate;
        }
    }
}
