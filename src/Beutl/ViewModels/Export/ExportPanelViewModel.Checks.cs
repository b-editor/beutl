using System.Collections.Concurrent;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.Export;

// What comes out of the export, and what the user should know before it starts.
internal sealed partial class ExportPanelViewModel
{
    private const string FFmpegComponentId = "ffmpeg";
    private const string AudioKey = "/audio";

    // How many pixels a second the last exports of each scene got through, which tells how long the next one takes. The one with
    // the same encoder tells it best.
    private static readonly ConcurrentDictionary<(Guid Scene, string Encoder), double> s_speeds = new();

    // Every setting and every step of a drag asks for a check, and one goes through the whole scene.
    private static readonly TimeSpan s_checkDelay = TimeSpan.FromMilliseconds(150);

    private int _checkVersion;
    private bool _isInstalling;

    // The check that was asked for last. It does not fail.
    internal Task Checking { get; private set; } = Task.CompletedTask;

    // The file in a line: its format, codecs, rates and color.
    public ReactivePropertySlim<string> Summary { get; } = new("");

    public ReactivePropertySlim<string> LengthText { get; } = new("");

    public ReactivePropertySlim<string> SizeText { get; } = new("");

    public ReactivePropertySlim<string> TimeText { get; } = new("");

    public CoreList<ExportNoticeViewModel> Notices { get; } = [];

    public ReactivePropertySlim<bool> CanExport { get; } = new();

    // ---- what comes out

    private void Describe()
    {
        // A scene of a few whole seconds needs no tenths.
        double length = ExportedRange.Duration.ToSeconds();
        LengthText.Value = ExportFormat.Length(ExportedRange.Duration, IsShort && Math.Abs(length - Math.Round(length)) >= 0.05);
        if (Purpose.Value == ExportPurpose.Extension || Draft.Value is not { Controller.Value: { } controller } draft)
        {
            Summary.Value = SizeText.Value = TimeText.Value = "";
            return;
        }

        string container = Path.GetExtension(controller.OutputFile).TrimStart('.').ToUpperInvariant();
        var parts = new List<string> { container == "M4A" && DescribeAudioCodec(controller) is { } codec ? codec : container };
        if (Purpose.Value == ExportPurpose.Gif)
        {
            VideoEncoderSettings video = controller.VideoSettings;
            parts.Add($"{video.DestinationSize.Value.Width} × {video.DestinationSize.Value.Height}");
            parts.Add($"{video.FrameRate.Value.ToDouble():0.##} fps");
            parts.Add(ExportStrings.Colors256);
        }
        else
        {
            if (controller.IsVideoEnabled) DescribeVideo(parts, controller);
            if (controller.IsAudioEnabled) DescribeAudio(parts, controller);
            if (controller.IsVideoEnabled) parts.Add(DescribeColor(controller.VideoSettings));
        }

        double? bytes = EstimateBytes(controller);
        SizeText.Value = draft.SizeLimit is not null ? string.Format(ExportStrings.AtMost, $"{SizeLimit:0.#} MB")
            : bytes is { } size ? ExportFormat.About(ExportFormat.Size(size))
            : "";
        if (Purpose.Value == ExportPurpose.Audio && bytes is not null) parts.Add(SizeText.Value);
        Summary.Value = string.Join(ExportFormat.Separator, parts);
        TimeText.Value = Estimate(draft) is { } time ? string.Format(ExportStrings.EstimatedTime, ExportFormat.About(ExportFormat.Time(time))) : "";
    }

    private static void DescribeVideo(List<string> parts, EncodingController controller)
    {
        VideoEncoderSettings video = controller.VideoSettings;
        if (DescribeVideoCodec(controller) is { } codec) parts.Add(codec);
        if (VideoRate(video) is { } rate) parts.Add(ExportFormat.About(ExportFormat.BitRate(rate)));
        else if (video is FFmpegVideoEncoderSettings && !video.IsUsed(video.Bitrate)) parts.Add("CRF");
    }

    private void DescribeAudio(List<string> parts, EncodingController controller)
    {
        AudioEncoderSettings audio = controller.AudioSettings;
        string rate = ExportFormat.BitRate(AudioRate(controller));
        if (Purpose.Value != ExportPurpose.Audio)
        {
            string? codec = DescribeAudioCodec(controller);
            parts.Add(codec is null ? rate : HasBitRate(controller) ? $"{codec} {rate}" : codec);
            return;
        }

        parts.Add(rate);
        parts.Add($"{audio.SampleRate.Value / 1000d:0.###} kHz");
        parts.Add(ExportFormat.Channels(audio.Channels.Value));
    }

    private static string DescribeColor(VideoEncoderSettings video)
        => video.GetDynamicRange() is { } range ? ExportFormat.Color(range)
            : video.DynamicRanges.Count > 0 ? ExportStrings.CustomColor
            : ExportFormat.Color(VideoDynamicRange.Sdr);

    // The settings of each encoder have a codec of their own. AVFoundation calls that of the sound a format.
    private static string ReadCodec(MediaEncoderSettings settings)
    {
        object? codec = (settings.Properties.FirstOrDefault(property => property.Name == "Codec")
                         ?? settings.Properties.FirstOrDefault(property => property.Name == "Format"))?.Value;
        string name = codec is CodecRecord record ? record.Name : codec?.ToString() ?? "";
        return name is "Default" or "Auto" ? "" : name;
    }

    // Null when the file decides it, and has none that every encoder agrees on.
    private static string? DescribeVideoCodec(EncodingController controller)
    {
        string name = ReadCodec(controller.VideoSettings);
        return name.ToLowerInvariant() switch
        {
            "" => EndingOf(controller) switch
            {
                ".mp4" or ".m4v" or ".mov" or ".mkv" => "H.264",
                ".webm" => "VP9",
                _ => null,
            },
            var known when known.Contains("265") || known.Contains("hevc") => "HEVC",
            var known when known.Contains("prores") => IsProRes4444(controller.VideoSettings) ? "ProRes 4444" : "ProRes 422",
            var known when known.Contains("av1") => "AV1",
            var known when known.Contains("vp9") => "VP9",
            var known when known.Contains("264") => "H.264",
            _ => name,
        };
    }

    private static string? DescribeAudioCodec(EncodingController controller)
    {
        string name = ReadCodec(controller.AudioSettings);
        return name.ToLowerInvariant() switch
        {
            "" => EndingOf(controller) switch
            {
                ".mp4" or ".m4v" or ".mov" or ".m4a" => "AAC",
                ".mp3" => "MP3",
                ".wav" => "PCM",
                ".webm" => "Opus",
                _ => null,
            },
            "float" => "PCM",
            "alac" or "applelossless" => "Apple Lossless",
            "mpeglayer3" => "MP3",
            var known when known.Contains("pcm") => "PCM",
            var known when known.Contains("aac") => "AAC",
            var known when known.Contains("mp3") => "MP3",
            var known when known.Contains("opus") => "Opus",
            _ => name.ToUpperInvariant(),
        };
    }

    private static string EndingOf(EncodingController controller) => Path.GetExtension(controller.OutputFile).ToLowerInvariant();

    private static bool IsProRes4444(VideoEncoderSettings video)
        => video is FFmpegVideoEncoderSettings ffmpeg
           && ffmpeg.Options.Value.Any(option => option is { Name.Value: "profile", Value.Value: "4" or "5" or "4444" or "4444xq" });

    // ProRes has a rate for each profile, which grows with the pixels and the frames. Null for another codec.
    private static double? ProResRate(VideoEncoderSettings video)
        => video is FFmpegVideoEncoderSettings ffmpeg && ffmpeg.Codec.Value.Name.StartsWith("prores", StringComparison.Ordinal)
            ? (IsProRes4444(video) ? 330e6 : 147e6) * video.DestinationSize.Value.Width * video.DestinationSize.Value.Height / (1920 * 1080)
              * video.FrameRate.Value.ToDouble() / 30
            : null;

    // In bits a second, or null when the picture decides it.
    private static double? VideoRate(VideoEncoderSettings video)
        => ProResRate(video) ?? (video.IsUsed(video.Bitrate) && video.Bitrate.Value > 0 ? video.Bitrate.Value : null);

    // What loses nothing has none, and takes about as much as its samples.
    private static bool HasBitRate(EncodingController controller)
        => controller.AudioSettings.IsUsed(controller.AudioSettings.Bitrate) && EndingOf(controller) != ".wav";

    private static double AudioRate(EncodingController controller)
    {
        AudioEncoderSettings audio = controller.AudioSettings;
        return HasBitRate(controller) ? audio.GetClosestBitrate(audio.Bitrate.Value) : audio.SampleRate.Value * 16d * audio.Channels.Value;
    }

    private double? EstimateBytes(EncodingController controller)
    {
        double? video = controller.IsVideoEnabled ? VideoRate(controller.VideoSettings) : 0;
        double audio = controller.IsAudioEnabled ? AudioRate(controller) : 0;
        return (video + audio) * ExportedRange.Duration.ToSeconds() / 8;
    }

    // ---- how long it takes

    // How long an export takes, or null before the first one of the scene.
    internal TimeSpan? Estimate(OutputViewModel output)
    {
        if (output.Controller.Value is not { } controller) return null;

        double speed = s_speeds.GetValueOrDefault(SpeedKey(output, controller));
        if (speed <= 0 && controller.IsVideoEnabled)
        {
            speed = s_speeds
                .FirstOrDefault(known => known.Key.Scene == Scene.Id.Value && !known.Key.Encoder.EndsWith(AudioKey, StringComparison.Ordinal)).Value;
        }

        return speed > 0 ? TimeSpan.FromSeconds(CountWork(output, controller) / speed) : null;
    }

    private void LearnSpeed(OutputProfileItem item)
    {
        if (item is
            {
                Result: { End: OutputEnd.Finished, Took.TotalSeconds: > 0.5 and var took },
                Context: OutputViewModel { Controller.Value: { } controller } output,
            })
            s_speeds[SpeedKey(output, controller)] = CountWork(output, controller) / took;
    }

    private (Guid, string) SpeedKey(OutputViewModel output, EncodingController controller)
        => (Scene.Id.Value, output.SelectedEncoder.Value?.GetType().Name + (controller.IsVideoEnabled ? "" : AudioKey));

    // The pixels that are rendered, as that takes most of the time. Sound alone counts as a small picture.
    private double CountWork(OutputViewModel output, EncodingController controller)
    {
        double seconds = (output.Range.Value ?? SceneRange).Duration.ToSeconds();
        if (!controller.IsVideoEnabled) return seconds * 1e6;

        PixelSize scene = Scene.FrameSize.Value;
        PixelSize size = controller.VideoSettings.DestinationSize.Value;
        double factor = output.SupersampleFactor.Value;
        return seconds * controller.VideoSettings.FrameRate.Value.ToDouble()
               * (((double)scene.Width * scene.Height * factor * factor) + ((double)size.Width * size.Height));
    }

    // ---- what could go wrong

    // Looks once the settings stay as they are for a moment. The slow part runs in the background, and only the last check that
    // was asked for shows.
    private void Check(bool atOnce = false)
    {
        int version = ++_checkVersion;
        // The settings keep the file of the last name that could be used, which nobody asked for.
        if (Purpose.Value != ExportPurpose.Extension && !(HasName && IsNameAllowed)) CanExport.Value = false;
        if (IsOpen.Value) Checking = CheckAsync(version, atOnce);
    }

    private async Task CheckAsync(int version, bool atOnce)
    {
        try
        {
            if (!atOnce) await Task.Delay(s_checkDelay);
            if (version != _checkVersion || _isDisposed || !IsOpen.Value) return;

            var notices = new List<ExportNoticeViewModel>();
            bool canExport = Purpose.Value == ExportPurpose.Extension
                ? Extension.Value is not null
                : await FindNoticesAsync(notices, Draft.Value);
            if (version != _checkVersion || _isDisposed) return;

            Notices.Replace(notices);
            CanExport.Value = canExport;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The checks before an export failed.");
        }
    }

    // False when something stands in the way of the export.
    private async Task<bool> FindNoticesAsync(List<ExportNoticeViewModel> notices, OutputViewModel draft)
    {
        bool canExport = true;
        if (!HasName || draft.DestinationFile.Value is not { } file)
        {
            Refuse(ExportStrings.FileNameInvalid);
            return false;
        }

        // The system would only refuse it after everything has been encoded.
        if (!IsNameAllowed)
        {
            Refuse(SettingsStrings.The_following_characters_are_not_allowed);
            return false;
        }

        if (Scene.Children.Count == 0) Refuse(ExportStrings.SceneEmpty);
        if (draft.Controller.Value is not { } controller)
        {
            Refuse(ExportStrings.NoEncoder);
            return false;
        }

        if (draft.SupersampleWarning.Value is { } tooLarge) Refuse(tooLarge);
        if (draft.SelectedEncoder.Value is FFmpegControlledEncodingExtension && FFmpeg is { } installer && await installer.FindInstalledAsync() is null)
        {
            notices.Add(new ExportNoticeViewModel(
                ExportStrings.NeedsFFmpeg, _isInstalling ? ExportStrings.Installing : ExportStrings.Install, () => InstallFFmpeg(installer), isWarning: false));
            canExport = false;
        }

        TimeRange range = ExportRange.From(Scene, ExportedRange);
        IReadOnlySet<string> sources = ExportSourceValidator.CollectRenderableSources(
            Scene, range, controller.IsVideoEnabled, controller.IsAudioEnabled, controller.VideoSettings.FrameRate.Value);
        double? bytes = EstimateBytes(controller);
        (IReadOnlyList<string> missing, bool exists, long? free) = await Task.Run(
            () => (ExportSourceValidator.GetMissingPaths(sources), File.Exists(file), GetFreeSpace(Path.GetDirectoryName(file))));
        if (missing.Count > 0)
        {
            notices.Add(new ExportNoticeViewModel(
                string.Format(ExportStrings.MissingMedia, missing.Count), ExportStrings.Relink, () => _ = _editor.ShowMissingMediaAsync()));
            canExport = false;
        }

        AddLengthNotice(notices, controller);
        AddEmptyEndNotice(notices);
        if (bytes is { } needed && needed > free)
            notices.Add(new ExportNoticeViewModel(string.Format(ExportStrings.NotEnoughSpace, ExportFormat.Size(needed), ExportFormat.Size(free.Value))));
        // The export that runs now keeps its place, and its file is replaced like any other.
        bool isWritten = _queue.Current.Value is { } current && WritesTo(current, file);
        if (!isWritten && FindQueuedFiles().Contains(file))
            notices.Add(new ExportNoticeViewModel(ExportStrings.SameNameInQueue, ExportStrings.AddNumber, AddNumber));
        else if (isWritten || exists) notices.Add(new ExportNoticeViewModel(ExportStrings.SameName, ExportStrings.AddNumber, AddNumber));
        return canExport;

        void Refuse(string text)
        {
            notices.Add(new ExportNoticeViewModel(text));
            canExport = false;
        }
    }

    private void AddLengthNotice(List<ExportNoticeViewModel> notices, EncodingController controller)
    {
        double seconds = ExportedRange.Duration.ToSeconds();
        (string Text, int Limit)? notice = Purpose.Value switch
        {
            ExportPurpose.X when seconds > 140.5 => (ExportStrings.TooLongForX, 140),
            ExportPurpose.Gif when seconds > 30 => (ExportStrings.LongGif, 15),
            ExportPurpose.Discord when seconds > 60 && controller.VideoSettings.Bitrate.Value < 1_000_000
                => (string.Format(ExportStrings.LowQualityForLength, ExportFormat.Length(ExportedRange.Duration)), 60),
            _ => null,
        };
        if (notice is not var (text, limit)) return;

        MediaTime length = MediaTime.FromSeconds(limit);
        notices.Add(new ExportNoticeViewModel(
            text, string.Format(ExportStrings.ShortenTo, ExportFormat.Length(length)), () => SetRange(new TimeRange(ExportedRange.Start, length))));
    }

    // Nothing is on the timeline any more, and the scene goes on.
    private void AddEmptyEndNotice(List<ExportNoticeViewModel> notices)
    {
        if (_range is not null || Scene.Children.Count == 0) return;

        TimeRange scene = SceneRange;
        MediaTime end = Scene.Children.Max(element => element.Range.End);
        MediaTime rest = scene.End - end;
        if (rest.ToSeconds() < 0.5 || end <= scene.Start) return;

        notices.Add(new ExportNoticeViewModel(
            string.Format(ExportStrings.EmptyEnd, ExportFormat.Time(TimeSpan.FromSeconds(rest.ToSeconds()))), ExportStrings.ExcludeFromRange,
            () => SetRange(TimeRange.FromRange(scene.Start, end))));
    }

    private void AddNumber()
    {
        bool isOwn = _hasOwnName;
        string taken = Draft.Value.DestinationFile.Value!;
        string extension = Path.GetExtension(taken);
        HashSet<string> queued = FindQueuedFiles();
        FileName.Value = NumberName(
            Path.GetFileNameWithoutExtension(taken), extension, file => queued.Contains(file) || File.Exists(file)) + extension;
        // The number is for this export. The next one asks again.
        _hasOwnName = isOwn;
    }

    // Null where the system does not tell, as for a folder on the network.
    private static long? GetFreeSpace(string? folder)
    {
        try
        {
            return folder is null ? null : new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(folder)! : folder).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private RuntimeComponentInstaller? FFmpeg
        => _editor.GetService<RuntimeComponentManager>()?.Installers.FirstOrDefault(installer => installer.Component.Id == FFmpegComponentId);

    private async void InstallFFmpeg(RuntimeComponentInstaller installer)
    {
        if (_isInstalling) return;

        _isInstalling = true;
        Check(atOnce: true);
        try
        {
            await installer.InstallAsync(reinstall: false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FFmpeg could not be installed from the export panel.");
        }
        finally
        {
            _isInstalling = false;
            // The lists of codecs were empty without it.
            if (!_isDisposed && Purpose.Value != ExportPurpose.Extension) SelectPurpose(Purpose.Value);
        }
    }
}
