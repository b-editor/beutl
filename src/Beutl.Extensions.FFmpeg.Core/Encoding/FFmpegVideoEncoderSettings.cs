using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Beutl.Collections;
using Beutl.FFmpegIpc;
using Beutl.Language;
using Beutl.Media.Encoding;
using Beutl.Serialization;

#if BEUTL_FFMPEG_WORKER
namespace Beutl.FFmpegWorker.Encoding;
#else
namespace Beutl.Extensions.FFmpeg.Encoding;
#endif

public sealed class AdditionalOption : CoreObject
{
    public AdditionalOption()
    {
        ScanProperties<AdditionalOption>();
    }

    public AdditionalOption(string name, string value)
        : this()
    {
        Name.Value = name;
        Value.Value = value;
    }

    public IProperty<string> Value { get; } = Property.CreateValue("");

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        if (context.Contains("Key"))
        {
            Name.Value = context.GetValue<string>("Key") ?? Name.Value;
        }
    }
}

public sealed class FFmpegVideoEncoderSettings : VideoEncoderSettings
{
    public FFmpegVideoEncoderSettings()
    {
        ScanProperties<FFmpegVideoEncoderSettings>();
        Options.ValueChanged += (_, e) => ObserveOptions(e.OldValue, e.NewValue);
        Options.Value =
        [
            new("preset", "medium"),
            new("crf", "22"),
            new("profile", "high")
        ];
        ContainerOptions.Value = [];
    }

    [Display(Name = nameof(Strings.PixelFormat), ResourceType = typeof(Strings))]
    public IProperty<int> Format { get; } = Property.CreateValue(FFPixelFormat.None);

    // Serialize and Deserialize write and read the codec by its name.
    [Display(Name = nameof(Strings.Codec), ResourceType = typeof(Strings))]
    [NotAutoSerialized]
    [ChoicesProvider(typeof(VideoCodecChoicesProvider))]
    public IProperty<CodecRecord> Codec { get; } = Property.CreateValue(CodecRecord.Default);

    [Display(Name = nameof(Strings.ColorPrimaries), ResourceType = typeof(Strings))]
    public IProperty<FFColorPrimaries> ColorPrimaries { get; } = Property.CreateValue(FFColorPrimaries.UNSPECIFIED);

    [Display(Name = nameof(Strings.ColorTransfer), ResourceType = typeof(Strings))]
    public IProperty<FFColorTransfer> ColorTrc { get; } = Property.CreateValue(FFColorTransfer.UNSPECIFIED);

    [Display(Name = nameof(Strings.YCbCrMatrix), ResourceType = typeof(Strings))]
    public IProperty<FFColorSpace> ColorSpace { get; } = Property.CreateValue(FFColorSpace.UNSPECIFIED);

    [Display(Name = nameof(Strings.ColorRange), ResourceType = typeof(Strings))]
    public IProperty<FFColorRange> ColorRange { get; } = Property.CreateValue(FFColorRange.UNSPECIFIED);

    public IProperty<CoreList<AdditionalOption>> Options { get; } = Property.CreateValue<CoreList<AdditionalOption>>(null!);

    [Display(Name = nameof(Strings.ContainerOptions), Description = nameof(Strings.ContainerOptions_Tip), ResourceType = typeof(Strings))]
    public IProperty<CoreList<AdditionalOption>> ContainerOptions { get; } = Property.CreateValue<CoreList<AdditionalOption>>(null!);

    public string? OutputFile { get; set; }

    // The options are edited in their list, and are a setting that has changed then too.
    private void ObserveOptions(CoreList<AdditionalOption>? before, CoreList<AdditionalOption>? after)
    {
        if (before is not null)
        {
            before.CollectionChanged -= OnOptionsEdited;
            before.Attached -= ObserveOption;
            before.Detached -= ForgetOption;
            foreach (AdditionalOption option in before) ForgetOption(option);
        }

        if (after is null) return;

        after.CollectionChanged += OnOptionsEdited;
        after.Attached += ObserveOption;
        after.Detached += ForgetOption;
        foreach (AdditionalOption option in after) ObserveOption(option);
    }

    private void ObserveOption(AdditionalOption option)
    {
        option.Name.ValueChanged += OnOptionsEdited;
        option.Value.ValueChanged += OnOptionsEdited;
    }

    private void ForgetOption(AdditionalOption option)
    {
        option.Name.ValueChanged -= OnOptionsEdited;
        option.Value.ValueChanged -= OnOptionsEdited;
    }

    private void OnOptionsEdited(object? sender, EventArgs e) => OnPropertyChanged(new PropertyChangedEventArgs(nameof(Options)));

    // x265 is told of the display that the video was made on, and players find it in the stream.
    private const string PqParams =
        "colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:range=limited"
        + ":master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1000,400:repeat-headers=1";
    private const string HlgParams = "repeat-headers=1";
    private const string X265Params = "x265-params";

    // GIF has colors and a timing of its own.
    private bool IsGif => Path.GetExtension(OutputFile)?.Equals(".gif", StringComparison.OrdinalIgnoreCase) == true;

    // ProRes and the like have the bits for HDR already. HEVC takes the place of H.264, which has none.
    private bool NeedsHevcForHdr => Codec.Value.Name is "Default" or "libx264" or "libx265";

    // Some builds of FFmpeg have no encoder for it.
    private static CodecRecord? FindHevc()
        => VideoCodecChoicesProvider.GetChoices().OfType<CodecRecord>().FirstOrDefault(codec => codec.Name == "libx265");

    public override IReadOnlyList<VideoDynamicRange> DynamicRanges
        => IsGif ? []
            : NeedsHevcForHdr && FindHevc() is null ? [VideoDynamicRange.Sdr]
            : [VideoDynamicRange.Sdr, VideoDynamicRange.Hdr10, VideoDynamicRange.Hlg];

    public override VideoDynamicRange? GetDynamicRange() => ColorTrc.Value switch
    {
        FFColorTransfer.SMPTE2084 => VideoDynamicRange.Hdr10,
        FFColorTransfer.ARIB_STD_B67 => VideoDynamicRange.Hlg,
        FFColorTransfer.UNSPECIFIED when ColorPrimaries.Value == FFColorPrimaries.UNSPECIFIED => VideoDynamicRange.Sdr,
        _ => null,
    };

    public override void SetDynamicRange(VideoDynamicRange range)
    {
        bool isHdr = range != VideoDynamicRange.Sdr;
        bool wasHdr = GetDynamicRange() is VideoDynamicRange.Hdr10 or VideoDynamicRange.Hlg;
        bool changesCodec = NeedsHevcForHdr;
        CodecRecord? hevc = isHdr && changesCodec ? FindHevc() : null;
        if (isHdr && changesCodec && hevc is null) return;

        ColorTrc.Value = range switch
        {
            VideoDynamicRange.Hdr10 => FFColorTransfer.SMPTE2084,
            VideoDynamicRange.Hlg => FFColorTransfer.ARIB_STD_B67,
            _ => FFColorTransfer.UNSPECIFIED,
        };
        ColorPrimaries.Value = isHdr ? FFColorPrimaries.BT2020 : FFColorPrimaries.UNSPECIFIED;
        ColorSpace.Value = isHdr ? FFColorSpace.BT2020_NCL : FFColorSpace.UNSPECIFIED;
        ColorRange.Value = isHdr ? FFColorRange.MPEG : FFColorRange.UNSPECIFIED;
        if (!changesCodec || (!isHdr && !wasHdr)) return;

        Format.Value = isHdr ? FFPixelFormat.YUV420P10LE : FFPixelFormat.None;
        Codec.Value = hevc ?? CodecRecord.Default;
        var options = Options.Value.Where(option => option.Name.Value is not ("profile" or X265Params)).ToList();
        options.Add(new AdditionalOption("profile", isHdr ? "main10" : "high"));
        if (isHdr) options.Add(new AdditionalOption(X265Params, range == VideoDynamicRange.Hdr10 ? PqParams : HlgParams));
        Options.Value = [.. options];
    }

    // ProRes has a rate for each profile and frames that all stand alone, and x264 and x265 follow crf where it is set.
    public override bool IsUsed(IProperty property)
    {
        if (IsGif) return ReferenceEquals(property, DestinationSize) || ReferenceEquals(property, FrameRate);

        bool isProRes = Codec.Value.Name.StartsWith("prores", StringComparison.Ordinal);
        return ReferenceEquals(property, Bitrate) ? !isProRes && !UsesCrf : !ReferenceEquals(property, KeyframeRate) || !isProRes;
    }

    private bool UsesCrf
        => Options.Value.FirstOrDefault(option => option.Name.Value == "crf")?.Value.Value is { Length: > 0 } crf
           && !crf.StartsWith('-')
           && (Codec.Value.Equals(CodecRecord.Default)
               ? Path.GetExtension(OutputFile)?.ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" or ".mkv"
               : Codec.Value.Name is "libx264" or "libx264rgb" or "libx265");

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        string? codecName = context.GetValue<string>(nameof(Codec));
        if (codecName != null)
        {
            Codec.Value = VideoCodecChoicesProvider.GetChoices()
                .Cast<CodecRecord>()
                .FirstOrDefault(i => i.Name == codecName, CodecRecord.Default);
        }

        SetOption(context, "Preset", "preset");
        SetOption(context, "Crf", "crf");
        SetOption(context, "Profile", "profile");
        SetOption(context, "Level", "level");
    }

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        context.SetValue(nameof(Codec), Codec.Value.Name);
    }

    private void SetOption(ICoreSerializationContext context, string key, string newKey)
    {
        if (!context.Contains(key)) return;

        string? value = context.GetValue<string>(key);
        if (string.IsNullOrEmpty(value)) return;
        bool unset = value.Equals("(unset)", StringComparison.OrdinalIgnoreCase);

        AdditionalOption? option = Options.Value.FirstOrDefault(i => i.Name.Value == newKey);
        if (option == null)
        {
            if (unset) return;
            option = new AdditionalOption(newKey, value);
            Options.Value.Add(option);
        }
        else
        {
            if (unset)
            {
                Options.Value.Remove(option);
                return;
            }

            option.Value.Value = value;
        }
    }
}

public class VideoCodecChoicesProvider : IChoicesProvider
{
    public static IReadOnlyList<object> GetChoices()
    {
#if !BEUTL_FFMPEG_WORKER
        return FFmpegWorkerCodecCache.GetVideoCodecs();
#else
        // The worker builds settings from IPC values and never deserializes them or shows choices.
        return [CodecRecord.Default];
#endif
    }
}
