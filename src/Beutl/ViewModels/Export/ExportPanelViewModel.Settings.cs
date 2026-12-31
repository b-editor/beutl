using System.ComponentModel;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.ViewModels.Export;

// What an export is for, and the choices that go with it.
internal sealed partial class ExportPanelViewModel
{
    private const string FolderKey = "Export.Folder";
    private const string PurposeKey = "Export.Purpose";

    private const string SizeChoice = "Size";
    private const string QualityChoice = "Quality";
    private const string RateChoice = "Rate";
    private const string AspectChoice = "Aspect";
    private const string FitChoice = "Fit";
    private const string LimitChoice = "Limit";
    private const string TypeChoice = "Type";
    private const string BackgroundChoice = "Background";

    private static readonly int[] s_heights = [720, 1080, 2160];
    private static readonly int[] s_youTubeHeights = [1080, 1440, 2160];
    private static readonly double[] s_youTubeRates = [8, 16, 40];
    private static readonly double[] s_quality = [0.5, 1, 2, 4];
    private static readonly int[] s_gifWidths = [480, 720, 1280];
    private static readonly int[] s_gifRates = [10, 15, 24];
    // What Discord takes without Nitro, with Nitro Basic, and on a server that is boosted to the full.
    private static readonly int[] s_limits = [20, 50, 100];
    private static readonly int[] s_audioRates = [128_000, 192_000, 320_000];
    private static readonly string[] s_audioTypes = [".mp3", ".m4a", ".wav"];
    private static readonly PixelSize[] s_verticalSizes = [new(1080, 1920), new(1080, 1350), new(1080, 1080)];

    // The options that the user chose, for each purpose, and those that stand while they have chosen none.
    private readonly Dictionary<(ExportPurpose, string), int> _options = [];
    private readonly Dictionary<string, int> _standards = [];
    private readonly SerialDisposable _draftChanges;
    // The scene that the settings were worked out for.
    private (PixelSize Size, Rational Rate, int SampleRate, int Channels) _format;
    private bool _isApplying;
    private bool _hasOwnName;

    public CoreList<ExportPurposeViewModel> Purposes { get; } = [];

    public ReactivePropertySlim<ExportPurpose> Purpose { get; } = new();

    public CoreList<ExportChoiceViewModel> Choices { get; } = [];

    // The output that the panel sets up. Exporting copies it into the queue.
    public ReactivePropertySlim<OutputViewModel> Draft { get; } = new();

    public ReactivePropertySlim<string> FileName { get; } = new("");

    public ReactivePropertySlim<string> Folder { get; } = new("");

    public ReactivePropertySlim<string> FolderName { get; } = new("");

    // A size and a limit of the user's own, which the last option of their rows stands for.
    private int CustomWidth { get; set; }

    private int CustomHeight { get; set; }

    private double CustomLimit { get; set; } = 10;

    private bool HasCustomSize => Choices.Any(choice => choice is { IsCustom.Value: true } && choice.Custom == CustomSizeField);

    private bool HasCustomLimit => Choices.Any(choice => choice is { IsCustom.Value: true } && choice.Custom == CustomLimitField);

    private ExportTextFieldViewModel CustomSizeField => field ??= new ExportTextFieldViewModel(
        ExportStrings.CustomSize, null, null, () => ExportFormat.FrameSize(new PixelSize(CustomWidth, CustomHeight)),
        text =>
        {
            if (!ExportFieldText.TryReadSize(text, out PixelSize size)) return;

            (CustomWidth, CustomHeight) = (size.Width, size.Height);
            Release(SizeChoice);
            ApplyChoices();
        });

    private ExportTextFieldViewModel CustomLimitField => field ??= new ExportTextFieldViewModel(
        ExportStrings.CustomSizeLimit, null, "MB", () => CustomLimit.ToString("0.#", CultureInfo.CurrentCulture),
        text =>
        {
            if (!ExportFieldText.TryReadNumber(text, out double limit) || limit is not (>= 1 and <= 10_000)) return;

            CustomLimit = limit;
            Release(LimitChoice);
            ApplyChoices();
        });

    public ReactivePropertySlim<bool> ShowsPicture { get; } = new(true);

    private (PixelSize, Rational, int, int) SceneFormat
        => (Scene.FrameSize.Value, Scene.GetFrameRate(), Scene.GetSampleRate(), Scene.GetChannelLayout().ChannelCount);

    private int Option(string id) => _options.TryGetValue((Purpose.Value, id), out int chosen) ? chosen : _standards.GetValueOrDefault(id);

    private void InitializeSettings()
    {
        Purposes.AddRange(ExportPurposeViewModel.CreateAll(SelectPurpose));
        FileName.Skip(1).Subscribe(OnFileNameEdited).DisposeWith(_disposables);
        RangeStart.Skip(1).Merge(RangeEnd.Skip(1)).Subscribe(_ => OnRangeDragged()).DisposeWith(_disposables);
        IsEndDragged.Skip(1).Subscribe(_ => UpdateThumbnail()).DisposeWith(_disposables);
    }

    // Starts as the last export was set.
    private void SelectFirstPurpose()
    {
        string movies = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        string folder = Preferences.Default.Get(FolderKey, movies);
        SetFolder(Directory.Exists(folder) ? folder
            : Directory.Exists(movies) ? movies
            : Scene.Uri is { } uri ? Path.GetDirectoryName(uri.LocalPath)!
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        UseSizeOfScene();
        SelectPurpose(Enum.TryParse(Preferences.Default.Get(PurposeKey, ""), out ExportPurpose last) && last < ExportPurpose.Preset ? last : ExportPurpose.Mp4);
    }

    private void SavePurpose()
    {
        Preferences.Default.Set(FolderKey, Folder.Value);
        Preferences.Default.Set(PurposeKey, Purpose.Value.ToString());
    }

    private void SelectPurpose(ExportPurpose purpose)
    {
        if (purpose == ExportPurpose.Preset && _preset is null) purpose = ExportPurpose.Mp4;
        if (purpose != ExportPurpose.Preset) _preset = null;
        ShowExtension(null);
        Purpose.Value = purpose;
        MarkPurpose();
        Quietly(() =>
        {
            StartDraft();
            SetName();
            UpdateDestination();
            _preset?.Apply(Draft.Value);
        });
        ShowsPicture.Value = purpose != ExportPurpose.Audio && Draft.Value.Controller.Value?.IsVideoEnabled != false;
        UpdatePresets();
        ShowChoices();
    }

    // The rows with what they come to for the scene as it is now.
    private void ShowChoices()
    {
        MoveRate();
        _format = SceneFormat;
        Choices.Replace(CreateChoices());
        ApplyChoices();
        if (Details.Value is not null) ShowDetailsOfDraft();
    }

    // The rates to choose from go by that of the scene, so the chosen one can have another place now, or none.
    private void MoveRate()
    {
        (ExportPurpose, string) key = (ExportPurpose.YouTube, RateChoice);
        if (_format.Rate == Scene.GetFrameRate() || !_options.TryGetValue(key, out int chosen)) return;

        Rational[] before = FrameRates(_format.Rate);
        int now = chosen < before.Length ? Array.IndexOf(FrameRates(Scene.GetFrameRate()), before[chosen]) : -1;
        if (now < 0) _options.Remove(key);
        else _options[key] = now;
    }

    // For a change that the panel makes itself, and not the user.
    private void Quietly(Action change)
    {
        bool before = _isApplying;
        _isApplying = true;
        try
        {
            change();
        }
        finally
        {
            _isApplying = before;
        }
    }

    // Works the settings out again when the scene has another size or other rates than they were worked out for. What was changed
    // on the page of details stays, but for a preset, which is applied to the new scene.
    private void FollowSceneFormat()
    {
        if (Draft.Value is null || _format == SceneFormat) return;

        if (new PixelSize(CustomWidth, CustomHeight) == _format.Size) UseSizeOfScene();
        if (Purpose.Value == ExportPurpose.Preset) SelectPurpose(ExportPurpose.Preset);
        else if (Purpose.Value != ExportPurpose.Extension) ShowChoices();
    }

    private void UseSizeOfScene()
    {
        (CustomWidth, CustomHeight) = (Scene.FrameSize.Value.Width, Scene.FrameSize.Value.Height);
        CustomSizeField.Refresh();
    }

    private void MarkPurpose()
    {
        foreach (ExportPurposeViewModel item in Purposes)
            item.IsSelected.Value = item.Purpose == Purpose.Value && item.Extension == Extension.Value?.Extension;
    }

    // Each purpose starts from the encoder's own settings.
    private void StartDraft()
    {
        OutputViewModel? before = Draft.Value;
        var draft = new OutputViewModel(_editor) { Computer = ExportsOn };
        Draft.Value = draft;
        _given.Clear();
        _draftChanges.Disposable = new CompositeDisposable(
            draft.Controller
                .Select(controller => controller is null
                    ? Observable.Empty<Unit>()
                    : Changes(controller.VideoSettings).Merge(Changes(controller.AudioSettings)))
                .Switch()
                .Merge(draft.SupersampleFactor.Skip(1).Select(_ => Unit.Default))
                .Merge(draft.PeakLimit.Skip(1).Select(_ => Unit.Default))
                .Subscribe(_ => ApplyChoices()),
            // Another encoder starts with settings of its own.
            draft.SelectedEncoder.Skip(1).Subscribe(_ =>
            {
                _given.Clear();
                ApplyChoices();
            }));
        before?.Dispose();

        static IObservable<Unit> Changes(INotifyPropertyChanged settings)
            => Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                    h => settings.PropertyChanged += h, h => settings.PropertyChanged -= h)
                .Select(_ => Unit.Default);
    }

    // The project gives its name to its only scene.
    private string SceneName
    {
        get
        {
            if (_elsewhere is not null) return _elsewhere.Name;

            Project? project = Scene.FindHierarchicalParent<Project>();
            Uri file = project?.Uri is { } uri && project.Items.OfType<ProjectSystem.Scene>().Count() == 1 ? uri : Scene.Uri!;
            return Path.GetFileNameWithoutExtension(file.LocalPath);
        }
    }

    // One that the queue still has to write is not taken twice, nor that of media in the scene, which the export would replace.
    private string CreateName()
    {
        string name = SceneName;
        name = Purpose.Value switch
        {
            ExportPurpose.YouTube => $"{name} YouTube",
            ExportPurpose.X => $"{name} X",
            ExportPurpose.Vertical => $"{name} {ExportStrings.Purpose_Vertical}",
            ExportPurpose.Discord => $"{name} Discord",
            ExportPurpose.Editing => $"{name} {ExportStrings.Purpose_Editing}",
            _ => name,
        };
        HashSet<string> taken = FindQueuedFiles();
        taken.UnionWith(ExportSourceValidator.CollectRenderableSources(Scene, SceneRange));
        return NumberName(name, FileExtension, taken.Contains);
    }

    // The name itself while it is free, and with the first number that is otherwise.
    private string NumberName(string name, string extension, Func<string, bool> isTaken)
    {
        string numbered = name;
        for (int number = 2; isTaken(Path.Combine(Folder.Value, numbered + extension)); number++) numbered = $"{name} {number}";
        return numbered;
    }

    // Once the queue has changed.
    private void RenewName()
    {
        if (_hasOwnName || Purpose.Value == ExportPurpose.Extension) return;

        SetName();
        UpdateDestination();
    }

    // A name of the user's own stays, with the ending of the format.
    private void SetName()
    {
        string name = _hasOwnName && HasName ? Path.GetFileNameWithoutExtension(FileName.Value) : CreateName();
        Quietly(() => FileName.Value = name + FileExtension);
    }

    private string FileExtension => Purpose.Value switch
    {
        ExportPurpose.Audio => s_audioTypes[Math.Min(Option(TypeChoice), s_audioTypes.Length - 1)],
        ExportPurpose.Gif => ".gif",
        ExportPurpose.Editing => ".mov",
        ExportPurpose.Preset when _preset is { } preset => OutputPresetService.GetFileExtension(preset),
        _ => ".mp4",
    };

    private void OnFileNameEdited(string name)
    {
        if (_isApplying) return;

        _hasOwnName = true;
        UpdateDestination();
        // An ending that is typed is a choice of the format.
        int type = Array.IndexOf(s_audioTypes, Path.GetExtension(name.Trim()).ToLowerInvariant());
        if (Purpose.Value == ExportPurpose.Audio && type >= 0 && type != Option(TypeChoice))
            Choices.Single(choice => choice.Id == TypeChoice).Options[type].Select();
        // A file for sound alone has settings of its own.
        else
            ApplyChoices();
    }

    // Shows the ending that the file gets, once the name has been typed.
    public void CompleteName()
    {
        if (!HasName || !IsNameAllowed || Draft.Value?.DestinationFile.Value is not { } file) return;

        Quietly(() => FileName.Value = Path.GetFileName(file));
    }

    private bool HasName => Path.GetFileNameWithoutExtension(FileName.Value.Trim()).Trim('.').Length > 0;

    private bool IsNameAllowed => FileName.Value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    public void SetFolder(string folder)
    {
        Folder.Value = folder;
        string name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
        FolderName.Value = name.Length > 0 ? name : folder;
        if (Draft.Value is null) return;

        UpdateDestination();
        Check();
    }

    // The settings go with the file, so there is always one, also while its name is typed anew.
    private void UpdateDestination()
    {
        string name = FileName.Value.Trim().TrimEnd('.');
        if (!HasName) return;

        OutputViewModel draft = Draft.Value;
        string file = Path.Combine(Folder.Value, name);
        // An ending that cannot be written is a part of the name, as in the dialogs of the systems.
        if (FindEncoder(file) is null && !file.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase)) file += FileExtension;
        draft.DestinationFile.Value = file;
        if (draft.SelectedEncoder.Value?.IsSupported(file) != true) draft.SelectedEncoder.Value = FindEncoder(file);
    }

    // The encoder of the system needs nothing else and uses its hardware, so it goes first. What it cannot write, FFmpeg can,
    // and it alone has ProRes and GIF on every system.
    private ControllableEncodingExtension? FindEncoder(string file)
    {
        bool needsFFmpeg = Purpose.Value is ExportPurpose.Editing or ExportPurpose.Gif;
        return _editor.GetRequiredService<ExtensionProvider>().GetExtensions<ControllableEncodingExtension>()
            .Where(encoder => encoder.IsSupported(file) && (!needsFFmpeg || encoder is FFmpegControlledEncodingExtension))
            .OrderBy(encoder => encoder is FFmpegControlledEncodingExtension)
            .FirstOrDefault();
    }

    private ExportChoiceViewModel[] CreateChoices()
    {
        PixelSize scene = Scene.FrameSize.Value;
        _standards.Clear();
        return Purpose.Value switch
        {
            ExportPurpose.Mp4 or ExportPurpose.X => [Size(s_heights), Quality(), Loudness(), .. Purpose.Value == ExportPurpose.Mp4 ? [Chapters()] : (ExportChoiceViewModel[])[]],
            ExportPurpose.YouTube => [Size(s_youTubeHeights, custom: false), Rate(), Loudness(), Chapters()],
            ExportPurpose.Vertical => [Aspect(), Fit(), Quality(), Loudness()],
            ExportPurpose.Discord => [Limit(), Loudness()],
            ExportPurpose.Audio => [Type(), AudioQuality(), Loudness(), Chapters()],
            ExportPurpose.Gif => [GifSize(), GifRate()],
            ExportPurpose.Editing => [Size(s_heights), Background(), Chapters()],
            ExportPurpose.Preset when ShowsPicture.Value => [Size(s_heights), Loudness(), Chapters()],
            ExportPurpose.Preset => [Loudness(), Chapters()],
            _ => [],
        };

        ExportChoiceViewModel Choice(string id, string name, IReadOnlyList<(string, string?)> options, int standard, ExportFieldViewModel? custom = null, object? below = null)
        {
            _standards[id] = standard;
            // An entry of another version can have an option that is not there.
            if (Option(id) >= options.Count) _options.Remove((Purpose.Value, id));
            return new ExportChoiceViewModel(id, name, options, Option(id), i =>
            {
                _options[(Purpose.Value, id)] = i;
                Release(id);
                if (id == TypeChoice) SetName();
                if (id == LoudnessChoice) RememberLoudness();
                if (id == ChaptersChoice) RememberChapters();
                ApplyChoices();
            }, custom, below);
        }

        ExportChoiceViewModel Size(int[] heights, bool custom = true)
        {
            var options = new List<(string, string?)>();
            foreach (int height in heights)
                options.Add((height == 2160 ? "4K" : $"{height}p", DescribeSize(ScaleTo(height))));
            if (custom) options.Add((ExportStrings.Custom, null));
            PixelSize start = Purpose.Value == ExportPurpose.Preset ? Draft.Value.Controller.Value?.VideoSettings.DestinationSize.Value ?? scene : scene;
            int same = Array.FindIndex(heights, height => ScaleTo(height) == start);
            if (same < 0 && start != scene)
            {
                (CustomWidth, CustomHeight) = (start.Width, start.Height);
                CustomSizeField.Refresh();
            }

            return Choice(SizeChoice, ExportStrings.FrameSize, options, same >= 0 ? same : custom ? heights.Length : 0, custom ? CustomSizeField : null);
        }

        ExportChoiceViewModel Quality() => Choice(QualityChoice, ExportStrings.Quality,
        [
            (ExportStrings.Low, ExportStrings.Quality_Low_Tip), (ExportStrings.Standard, ExportStrings.Quality_Standard_Tip),
            (ExportStrings.High, ExportStrings.Quality_High_Tip), (ExportStrings.Highest, ExportStrings.Quality_Highest_Tip),
        ], 1);

        ExportChoiceViewModel Rate()
        {
            Rational[] rates = FrameRates(Scene.GetFrameRate());
            int same = Array.IndexOf(rates, Scene.GetFrameRate());
            return Choice(RateChoice, ExportStrings.FrameRate,
                [.. rates.Select((rate, i) => (ExportFormat.FrameRate(rate), i == same ? ExportStrings.FrameRate_Same_Tip : null))], same);
        }

        ExportChoiceViewModel Aspect()
            => Choice(AspectChoice, ExportStrings.AspectRatio,
                [.. new[] { "9:16", "4:5", "1:1" }.Zip(s_verticalSizes, (name, size) => (name, (string?)ExportFormat.FrameSize(size)))], 0);

        ExportChoiceViewModel Fit() => Choice(FitChoice, ExportStrings.SizeAdjustment,
            [(ExportStrings.Crop, ExportStrings.Crop_Tip), (ExportStrings.ShowAll, ExportStrings.ShowAll_Tip)], 0);

        ExportChoiceViewModel Background() => Choice(BackgroundChoice, ExportStrings.Background,
            [(ExportStrings.Opaque, ExportStrings.Opaque_Tip), (ExportStrings.Transparent, ExportStrings.Transparent_Tip)], 0);

        ExportChoiceViewModel Limit() => Choice(LimitChoice, ExportStrings.SizeLimit,
            [.. s_limits.Select(limit => $"{limit} MB").Append(ExportStrings.Custom).Select(name => (name, (string?)ExportStrings.SizeLimit_Tip))],
            0, CustomLimitField);

        ExportChoiceViewModel Type() => Choice(TypeChoice, ExportStrings.Format, [("MP3", null), ("AAC", null), ("WAV", null)], 0);

        ExportChoiceViewModel AudioQuality() => Choice(QualityChoice, ExportStrings.AudioQuality,
        [
            .. new[] { ExportStrings.Low, ExportStrings.Standard, ExportStrings.High }
                .Zip(s_audioRates, (name, rate) => (name, (string?)ExportFormat.BitRate(ForChannels(rate, CountChannels())))),
        ], 1);

        ExportChoiceViewModel Loudness() => Choice(LoudnessChoice, ExportStrings.Loudness,
        [
            (ExportStrings.Loudness_Unchanged, null),
            .. s_loudness.Zip([ExportStrings.Loudness_Video_Tip, ExportStrings.Loudness_Podcast_Tip], (lufs, tip) => (ExportFormat.Number(lufs), (string?)tip)),
            (ExportStrings.Custom, null),
        ], FindLoudnessOption(), CustomLoudnessField, _loudness);

        ExportChoiceViewModel Chapters() => Choice(ChaptersChoice, ExportStrings.Chapters,
            [(ExportStrings.Chapters_None, null), (ExportStrings.Chapters_Markers, ExportStrings.Chapters_Markers_Tip)], RememberedChapters, below: _chapters);

        ExportChoiceViewModel GifSize() => Choice(SizeChoice, ExportStrings.FrameSize,
        [
            .. new[] { ExportStrings.Small, ExportStrings.Medium, ExportStrings.Large }
                .Zip(s_gifWidths, (name, width) => (name, (string?)DescribeSize(ScaleToWidth(width)))),
        ], 0);

        ExportChoiceViewModel GifRate()
            => Choice(RateChoice, ExportStrings.FrameRate, [.. s_gifRates.Select(rate => ($"{rate} fps", (string?)null))], 1);

        string DescribeSize(PixelSize size) => string.Format(
            size == scene ? ExportStrings.Size_Same_Tip
            : (long)size.Width * size.Height > (long)scene.Width * scene.Height ? ExportStrings.Size_Larger_Tip
            : ExportStrings.Size_Smaller_Tip, ExportFormat.FrameSize(size));
    }

    // 30 and 60 frames a second. The one of the scene stands in for the one that it is close to, and beside them otherwise.
    private static Rational[] FrameRates(Rational scene) =>
    [
        .. new[] { new Rational(30, 1), new Rational(60, 1) }
            .Where(rate => Math.Abs(rate.ToDouble() - scene.ToDouble()) > 0.1)
            .Append(scene)
            .OrderBy(rate => rate.ToDouble()),
    ];

    // With the scene's aspect ratio, and the shorter side as named.
    private PixelSize ScaleTo(int shorter)
    {
        PixelSize scene = Scene.FrameSize.Value;
        double scale = (double)shorter / Math.Max(1, Math.Min(scene.Width, scene.Height));
        return new PixelSize(Even(scene.Width * scale), Even(scene.Height * scale));
    }

    // For a GIF, which takes odd sizes too.
    private PixelSize ScaleToWidth(int width)
    {
        PixelSize scene = Scene.FrameSize.Value;
        return new PixelSize(width, Math.Max(1, (int)Math.Round((double)width * scene.Height / Math.Max(1, scene.Width))));
    }

    private static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2) * 2);
}
