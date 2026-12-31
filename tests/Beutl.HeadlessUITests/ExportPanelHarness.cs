using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Graphics.Shapes;
using Beutl.Media.Encoding;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Export;

namespace Beutl.HeadlessUITests;

// The export panel of a new scene, open, with a folder of the test's own to export to. FFmpeg's encoder is there for its
// settings, as in the app; the files are written by a PanelEncoder.
internal sealed class ExportPanelHarness : IDisposable
{
    private const int PackageId = 619100;

    private readonly EditViewModel? _editor;
    private readonly Func<ExportPanelViewModel> _findPanel;

    private ExportPanelHarness(EditViewModel? editor, Func<ExportPanelViewModel> findPanel, PanelEncoder encoder, string folder)
    {
        _editor = editor;
        _findPanel = findPanel;
        Encoder = encoder;
        Folder = folder;
    }

    // Of a scene of this computer.
    public EditViewModel Editor => _editor!;

    public Scene Scene => Panel.Scene;

    public ExportPanelViewModel Panel => _findPanel();

    public PanelEncoder Encoder { get; }

    public string Folder { get; }

    public VideoEncoderSettings Video => Panel.Draft.Value.Controller.Value!.VideoSettings;

    public AudioEncoderSettings Audio => Panel.Draft.Value.Controller.Value!.AudioSettings;

    public IEnumerable<string> Notices => Panel.Notices.Select(notice => notice.Text);

    // seconds is how long the scene is, and filled how much of it the rectangle in it takes, which is all unless it is given.
    public static async Task<ExportPanelHarness> OpenAsync(
        string name, int width = 1920, int height = 1080, double seconds = 10, double? filled = null, int frameRate = 30, int sampleRate = 48000)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            name, width, height, frameRate, sampleRate, MediaTime.FromSeconds(seconds));
        if (filled is not 0)
        {
            await TestShell.AddElementAsync(
                editor, () => new RectShape { Width = { Value = 200 }, Height = { Value = 100 } }, MediaTime.Zero, MediaTime.FromSeconds(filled ?? seconds));
        }

        ExportPanelHarness harness = Attach(editor);
        await harness.OpenPanelAsync();
        return harness;
    }

    // For a scene that is open already.
    public static ExportPanelHarness Attach(EditViewModel editor)
        => Attach(editor, () => editor.ExportPanel, Path.Combine(TestShell.ProjectRoot(editor), "exports"));

    // For another panel than that of an editor.
    public static ExportPanelHarness Attach(Func<ExportPanelViewModel> findPanel, string folder) => Attach(null, findPanel, folder);

    private static ExportPanelHarness Attach(EditViewModel? editor, Func<ExportPanelViewModel> findPanel, string folder)
    {
        var encoder = new PanelEncoder();
        TestShell.Extensions.AddExtensions(PackageId, [encoder, new FFmpegControlledEncodingExtension()]);
        ListCodecs();
        Directory.CreateDirectory(folder);
        // The panel starts as the last export was set, which another test may have left.
        Preferences.Default.Set("Export.Folder", folder);
        Preferences.Default.Set("Export.Purpose", "");
        Preferences.Default.Set("Export.Computer", "");
        foreach (ExportPurpose purpose in Enum.GetValues<ExportPurpose>()) Preferences.Default.Set($"Export.Loudness.{purpose}", "");
        return new ExportPanelHarness(editor, findPanel, encoder, folder);
    }

    // Whatever FFmpeg this computer has.
    public static void ListCodecs()
        => FFmpegWorkerCodecCache.Set(
            [CodecRecord.Default, new CodecRecord("libx265", "H.265"), new CodecRecord("prores_ks", "ProRes")],
            [CodecRecord.Default, new CodecRecord("pcm_s16le", "PCM")]);

    public async Task OpenPanelAsync()
    {
        Panel.Toggle();
        await SettleAsync();
    }

    // Until the notices are those of what the panel is set to now.
    public async Task SettleAsync()
    {
        await Panel.Checking;
        HeadlessTestHelpers.Settle();
    }

    public async Task SelectAsync(ExportPurpose purpose)
    {
        Panel.Purposes.Single(item => item.Purpose == purpose).Select();
        await SettleAsync();
    }

    // Chooses the option of a row, both by their texts.
    public async Task ChooseAsync(string row, string option)
    {
        Panel.Choices.Single(choice => choice.Name == row).Options.Single(item => item.Text == option).Select();
        await SettleAsync();
    }

    public async Task ActOnAsync(string action)
    {
        Panel.Notices.Single(notice => notice.Action == action).Act();
        await SettleAsync();
    }

    public string PathOf(string file) => Path.Combine(Folder, file);

    // Sets up an export of the sound alone, which needs no renderer.
    public async Task NameSoundAsync(string file)
    {
        await SelectAsync(ExportPurpose.Audio);
        Panel.FileName.Value = file;
        await SettleAsync();
    }

    public async Task AddSoundAsync(string file)
    {
        await NameSoundAsync(file);
        Panel.AddToQueue();
        HeadlessTestHelpers.Settle();
    }

    public Task WaitUntilIdleAsync()
        => HeadlessTestHelpers.WaitUntilAsync(() => !Panel.IsQueueRunning.Value, TestLimits.Hang, "The queue did not end.");

    // Exports stand still half way from now on, until the result is set or the test ends.
    public TaskCompletionSource Hold()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Encoder.Release = hold.Task;
        return hold;
    }

    public Task WaitUntilHalfWayAsync()
        => HeadlessTestHelpers.WaitUntilAsync(
            () => Panel.ActiveJobs.Any(job => job.Ratio.Value > 0), TestLimits.Hang, "The export did not get half way.");

    public static void RemoveEncoders()
    {
        TestShell.Extensions.RemoveExtensions(PackageId);
        FFmpegWorkerCodecCache.Invalidate();
    }

    public void Dispose()
    {
        // An export that is left would hold the workspace, which the tests share.
        Panel.StopAll();
        RemoveEncoders();
    }
}

// Writes files with the endings that the export panel uses, and can hold them back, fail or write more than was asked for.
internal sealed class PanelEncoder : ControllableEncodingExtension
{
    private static readonly string[] s_sound = [".mp3", ".m4a", ".wav"];
    private readonly List<(string File, int Bitrate)> _encoded = [];

    public override string DisplayName => "Test encoder";

    // The files that were encoded, with the bit rate of their pictures, in order.
    public IReadOnlyList<(string File, int Bitrate)> Encoded => _encoded;

    // How many files it has begun to encode.
    public int Started { get; private set; }

    // How many bytes a file gets for the settings of its picture.
    public Func<VideoEncoderSettings, int> Length { get; set; } = _ => 1000;

    // Waited for before a file is written.
    public Task Release { get; set; } = Task.CompletedTask;

    // Called with the picture and the sound of each file before it is encoded.
    public Func<IFrameProvider, ISampleProvider, Task>? Encoding { get; set; }

    public Exception? Failure { get; set; }

    // The highest bit rate that its sound takes.
    public int HighestAudioBitrate { get; set; } = int.MaxValue;

    public override IEnumerable<string> SupportExtensions() => [".mp4", .. s_sound];

    public override EncodingController CreateController(string file) => new Controller(file, this);

    private sealed class AudioSettingsWithLimit(PanelEncoder owner) : AudioEncoderSettings
    {
        public override int GetClosestBitrate(int bitrate) => Math.Min(bitrate, owner.HighestAudioBitrate);
    }

    private sealed class Controller(string file, PanelEncoder owner) : EncodingController(file)
    {
        public override bool IsVideoEnabled => !s_sound.Contains(Path.GetExtension(OutputFile));

        public override VideoEncoderSettings VideoSettings { get; } = new();

        public override AudioEncoderSettings AudioSettings { get; } = new AudioSettingsWithLimit(owner);

        public override async ValueTask Encode(IFrameProvider frames, ISampleProvider samples, CancellationToken token)
        {
            owner.Started++;
            if (owner.Encoding is { } encoding) await encoding(frames, samples);
            if (!owner.Release.IsCompleted)
            {
                // Half of it, so that there is progress to show. A report that follows the start too closely is not published.
                using AudioBuffer? half = await samples.ReadNextSamples((int)(samples.SampleCount / 2));
                await Task.Delay(OutputProgressTracker.PublishInterval * 2, token);
                using AudioBuffer? next = await samples.ReadNextSamples(1);
                await owner.Release.WaitAsync(token);
            }

            if (owner.Failure is { } failure) throw failure;

            owner._encoded.Add((Path.GetFileName(OutputFile), VideoSettings.Bitrate.Value));
            await File.WriteAllBytesAsync(OutputFile, new byte[owner.Length(VideoSettings)], token);
        }
    }
}
