using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.ProjectSystem;
using Beutl.Services.OtherComputers;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.ViewModels.Export;

// Every setting of the encoder: first those that all encoders share, in the units people know them by, then its own.
internal sealed class ExportDetailsViewModel : IDisposable
{
    private static readonly Rational[] s_frameRates =
        [new(24000, 1001), new(24, 1), new(25, 1), new(30000, 1001), new(30, 1), new(50, 1), new(60000, 1001), new(60, 1), new(120, 1)];
    private static readonly int[] s_sampleRates = [22050, 32000, 44100, 48000, 96000];
    private static readonly int[] s_channels = [1, 2, 6, 8];

    private readonly IExportEditor _editor;
    private readonly OutputViewModel _output;
    private readonly Scene _scene;
    private readonly bool _showsFrameSize;
    private readonly SerialDisposable _changes = new();
    private readonly IDisposable _controllerChanges;

    // showsFrameSize is for a purpose whose own choices do not take any size.
    public ExportDetailsViewModel(IExportEditor editor, OutputViewModel output, bool showsFrameSize)
    {
        _editor = editor;
        _output = output;
        _scene = editor.Scene;
        _showsFrameSize = showsFrameSize;
        _controllerChanges = output.Controller.Subscribe(Build);
    }

    public OutputViewModel Output => _output;

    public CoreList<ExportFieldViewModel> Video { get; } = [];

    public CoreList<ExportFieldViewModel> Audio { get; } = [];

    public ReactivePropertySlim<bool> HasVideo { get; } = new();

    public ReactivePropertySlim<bool> HasAudio { get; } = new();

    // Whether there is a picture as the settings stand.
    public ReactivePropertySlim<bool> UsesVideo { get; } = new();

    private void Build(EncodingController? controller)
    {
        Clear();
        if (controller is null) return;

        VideoEncoderSettings video = controller.VideoSettings;
        AudioEncoderSettings audio = controller.AudioSettings;
        // One that was turned off keeps the codec, which turns it on again.
        HasVideo.Value = controller.IsVideoEnabled || IsTurnedOff(video);
        HasAudio.Value = controller.IsAudioEnabled || IsTurnedOff(audio);
        ExportFieldViewModel[] ownVideo = OwnFields(video, typeof(VideoEncoderSettings));
        ExportFieldViewModel[] ownAudio = OwnFields(audio, typeof(AudioEncoderSettings));
        // The codec decides what the others mean, so it comes first.
        Video.AddRange(ownVideo.Take(1));
        if (_showsFrameSize) Video.Add(FrameSize(video));
        Video.AddRange([FrameRate(video), BitRate(video, video.Bitrate, 1e6, "Mbps")]);
        if (video.DynamicRanges.Count > 1) Video.Add(Color(video));
        Video.Add(KeyFrames(video));
        Video.AddRange(ownVideo.Skip(1));
        Audio.AddRange(ownAudio.Take(1));
        Audio.AddRange([BitRate(audio, audio.Bitrate, 1e3, "kbps"), SampleRate(audio), Channels(audio)]);
        Audio.AddRange(ownAudio.Skip(1));
        Audio.Add(PeakLimit(_output));

        PropertyChangedEventHandler refresh = (_, _) => Refresh(controller);
        video.PropertyChanged += refresh;
        audio.PropertyChanged += refresh;
        _changes.Disposable = Disposable.Create(() =>
        {
            video.PropertyChanged -= refresh;
            audio.PropertyChanged -= refresh;
        });
        Refresh(controller);
    }

    private static bool IsTurnedOff(MediaEncoderSettings settings)
        => settings.Properties.Any(property => property is { Name: "Codec", Value: Enum codec } && codec.ToString() == "None");

    private void Refresh(EncodingController controller)
    {
        UsesVideo.Value = controller.IsVideoEnabled;
        foreach (ExportFieldViewModel field in Video.Concat(Audio).ToArray()) field.Refresh();
    }

    // The settings that the encoder adds to those of the base type, the codec first.
    private ExportFieldViewModel[] OwnFields(MediaEncoderSettings settings, Type shared)
    {
        HashSet<string> known = [.. shared.GetProperties().Select(property => property.Name)];
        var fields = new List<(bool IsCodec, ExportFieldViewModel Field)>();
        foreach (IProperty property in settings.Properties.Where(property => !known.Contains(property.Name) && !settings.IsOwnField(property)))
        {
            var editors = new EncoderSettingsViewModel(settings, _editor.GetRequiredService<ExtensionProvider>(), _editor, candidate => ReferenceEquals(candidate, property));
            if (editors.Properties.Count == 0)
            {
                editors.Dispose();
                continue;
            }

            bool isCodec = property.Name == "Codec"
                           || property.GetAttributes()?.OfType<DisplayAttribute>().FirstOrDefault()?.GetName() == Strings.Codec;
            fields.Add((isCodec, new ExportEditorFieldViewModel(editors, () => settings.IsUsed(property))));
        }

        return [.. fields.OrderByDescending(field => field.IsCodec).Select(field => field.Field)];
    }

    private static ExportTextFieldViewModel FrameSize(VideoEncoderSettings video) => new(
        ExportStrings.FrameSize, null, null,
        () => ExportFormat.FrameSize(video.DestinationSize.Value),
        text =>
        {
            if (ExportFieldText.TryReadSize(text, out PixelSize size)) video.DestinationSize.Value = size;
        }, () => video.IsUsed(video.DestinationSize));

    private ExportListFieldViewModel FrameRate(VideoEncoderSettings video) => new(
        ExportStrings.FrameRate, Strings.FrameRate_Tip, () => video.FrameRate.Value, value => video.FrameRate.Value = (Rational)value,
        current => List(current, _scene.GetFrameRate(), s_frameRates, ExportFormat.FrameRate), () => video.IsUsed(video.FrameRate));

    private ExportListFieldViewModel SampleRate(AudioEncoderSettings audio) => new(
        ExportStrings.SampleRate, Strings.SampleRate_Tip, () => audio.SampleRate.Value, value => audio.SampleRate.Value = (int)value,
        current => List(current, _scene.GetSampleRate(), s_sampleRates, ExportFormat.SampleRate), () => audio.IsUsed(audio.SampleRate));

    private static ExportListFieldViewModel Color(VideoEncoderSettings video)
    {
        // What the settings of the color come to when they are none of the usual sets.
        const string Other = "";
        return new ExportListFieldViewModel(
            ExportStrings.Color, null, () => (object?)video.GetDynamicRange() ?? Other,
            value => { if (value is VideoDynamicRange range) video.SetDynamicRange(range); },
            current =>
            [
                .. video.DynamicRanges.Select(range => new ExportFieldOption(ExportFormat.Color(range), null, range)),
                .. current is string ? new[] { new ExportFieldOption(ExportStrings.Custom, null, Other) } : [],
            ]);
    }

    private static ExportListFieldViewModel Channels(AudioEncoderSettings audio) => new(
        ExportStrings.AudioChannels, Strings.Channels_Tip, () => audio.Channels.Value, value => audio.SetChannels((int)value),
        current => [.. s_channels.Append((int)current).Distinct().Order().Select(count => new ExportFieldOption(ExportFormat.Channels(count), null, count))],
        () => audio.IsUsed(audio.Channels));

    // The value of the scene first, then the usual ones, and the one that is set where it is none of them.
    private static ExportFieldOption[] List<T>(object current, T scene, IEnumerable<T> usual, Func<T, string> describe)
        where T : struct, IComparable<T>
    {
        var value = (T)current;
        return
        [
            new ExportFieldOption(ExportStrings.SameAsScene, describe(scene), scene),
            .. usual.Append(value).Distinct().Where(item => !item.Equals(scene)).Order().Select(item => new ExportFieldOption(describe(item), null, item)),
        ];
    }

    private static ExportTextFieldViewModel BitRate(MediaEncoderSettings settings, IProperty<int> property, double unit, string name) => new(
        ExportStrings.Bitrate, Strings.Bitrate_Tip, name,
        () => property.Value <= 0 ? "" : (property.Value / unit).ToString("0.#", CultureInfo.CurrentCulture),
        text => Set(property, text, unit), () => settings.IsUsed(property));

    // Of a sound that gets another loudness.
    private static ExportTextFieldViewModel PeakLimit(OutputViewModel output) => new(
        ExportStrings.PeakLimit, ExportStrings.PeakLimit_Tip, "dBTP", () => ExportFormat.Number(output.PeakLimit.Value),
        text =>
        {
            // No limit is above 0, so a number without its sign can only mean the one below.
            if (ExportFieldText.TryReadNumber(text, out double limit) && LoudnessTarget.IsPeakLimit(-Math.Abs(limit))) output.PeakLimit.Value = -Math.Abs(limit);
        }, () => output.Loudness.Value is not null);

    private static ExportTextFieldViewModel KeyFrames(VideoEncoderSettings video) => new(
        ExportStrings.KeyframeInterval, Strings.KeyframeRate_Tip, ExportStrings.FrameUnit,
        () => video.KeyframeRate.Value <= 0 ? "" : video.KeyframeRate.Value.ToString(CultureInfo.CurrentCulture),
        text => Set(video.KeyframeRate, text, 1), () => video.IsUsed(video.KeyframeRate));

    private static void Set(IProperty<int> property, string text, double unit)
    {
        // The encoders that choose it themselves have that as the default.
        if (text.Trim().Length == 0) property.Value = property.DefaultValue;
        else if (ExportFieldText.TryReadNumber(text, out double number) && number > 0 && number * unit <= int.MaxValue)
            property.Value = (int)Math.Round(number * unit);
    }

    private void Clear()
    {
        _changes.Disposable = null;
        ExportFieldViewModel[] fields = [.. Video, .. Audio];
        Video.Clear();
        Audio.Clear();
        foreach (ExportFieldViewModel field in fields) field.Dispose();
    }

    public void Dispose()
    {
        _controllerChanges.Dispose();
        Clear();
    }
}
