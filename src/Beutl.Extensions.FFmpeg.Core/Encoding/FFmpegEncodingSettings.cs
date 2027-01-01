using System.ComponentModel.DataAnnotations;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.Language;

#if BEUTL_FFMPEG_WORKER
namespace Beutl.FFmpegWorker.Encoding;
#else
namespace Beutl.Extensions.FFmpeg.Encoding;
#endif

// How many threads encode and which hardware does depend on the machine's CPU and GPU.
[SyncScope(SettingSyncScope.PerEnvironment)]
public sealed class FFmpegEncodingSettings : ExtensionSettings
{
    public FFmpegEncodingSettings()
    {
        ScanProperties<FFmpegEncodingSettings>();
        ThreadCount.ValueChanged += (_, _) => OnChanged();
        Acceleration.ValueChanged += (_, _) => OnChanged();
    }

    [Display(Name = nameof(Strings.ThreadCount), Description = nameof(Strings.ThreadCount_Description), ResourceType = typeof(Strings))]
    public IProperty<int> ThreadCount { get; } = Property.CreateValue(-1);

    [Display(Name = nameof(Strings.HardwareAcceleration), ResourceType = typeof(Strings))]
    public IProperty<AccelerationOptions> Acceleration { get; } = Property.CreateValue(AccelerationOptions.Software);

    public enum AccelerationOptions
    {
        [Display(Name = nameof(Strings.Off), ResourceType = typeof(Strings))] Software,
        [Display(Name = nameof(Strings.Automatic), ResourceType = typeof(Strings))] Auto,
        VDPAU,
        CUDA,
        VAAPI,
        DXVA2,
        QSV,
        VideoToolbox,
        D3D11VA,
        DRM,
        OpenCL,
        MediaCodec,
        Vulkan
    }
}
