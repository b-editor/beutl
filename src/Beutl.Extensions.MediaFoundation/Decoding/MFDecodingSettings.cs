using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

using Beutl.Configuration;
using Beutl.Extensibility;

#if MF_BUILD_IN
namespace Beutl.Embedding.MediaFoundation.Decoding;
#else
namespace Beutl.Extensions.MediaFoundation.Decoding;
#endif

// The seek threshold and the buffer size depend on the machine's memory. They are for the settings file, not for the settings page.
[SyncScope(SettingSyncScope.PerEnvironment)]
public sealed class MFDecodingSettings : ExtensionSettings
{
    public MFDecodingSettings()
    {
        ScanProperties<MFDecodingSettings>();
        ThresholdFrameCount.ValueChanged += (_, _) => OnChanged();
        MaxVideoBufferSize.ValueChanged += (_, _) => OnChanged();
    }

    [Range(1, int.MaxValue), Browsable(false)]
    public IProperty<int> ThresholdFrameCount { get; } = Property.CreateValue(30);

    [Range(1, int.MaxValue), Browsable(false)]
    public IProperty<int> MaxVideoBufferSize { get; } = Property.CreateValue(4);
}
