using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Beutl.Configuration;
using Beutl.Extensibility;

namespace Beutl.Extensions.AVFoundation.Decoding;

// The seek thresholds and the buffer sizes depend on the machine's memory. They are for the settings file, not for the settings page.
[SyncScope(SettingSyncScope.PerEnvironment)]
public sealed class AVFDecodingSettings : ExtensionSettings
{
    public AVFDecodingSettings()
    {
        ScanProperties<AVFDecodingSettings>();
        ThresholdFrameCount.ValueChanged += (_, _) => OnChanged();
        ThresholdSampleCount.ValueChanged += (_, _) => OnChanged();
        MaxVideoBufferSize.ValueChanged += (_, _) => OnChanged();
        MaxAudioBufferSize.ValueChanged += (_, _) => OnChanged();
    }

    [Range(1, int.MaxValue), Browsable(false)]
    public IProperty<int> ThresholdFrameCount { get; } = Property.CreateValue(30);

    [Range(1, int.MaxValue), Browsable(false)]
    public IProperty<int> ThresholdSampleCount { get; } = Property.CreateValue(30000);

    [Range(1, int.MaxValue), Browsable(false)]
    public IProperty<int> MaxVideoBufferSize { get; } = Property.CreateValue(4);

    [Range(1, int.MaxValue), Browsable(false)]
    public IProperty<int> MaxAudioBufferSize { get; } = Property.CreateValue(20);
}
