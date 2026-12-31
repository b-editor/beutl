using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Export;
using Beutl.Views.Export;

namespace Beutl.HeadlessUITests;

// The loudness of an export: what the panel measures and says, and what the file gets.
[TestFixture, NonParallelizable]
public sealed class ExportPanelLoudnessTests
{
    private const int Rate = 48000;
    private const string Unchanged = "変更なし";

    [TearDown]
    public void RemoveEncoders() => ExportPanelHarness.RemoveEncoders();

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_panel_says_how_loud_the_scene_is_and_what_changes_for_a_target()
    {
        using var theme = new DarkBorderTheme();
        using ExportPanelHarness harness = await OpenAsync("loudness-panel");
        var view = new ExportPanelView { DataContext = harness.Panel };
        var window = new Window { Content = view, Width = 440, Height = 780 };
        try
        {
            window.Show();
            ExportChoiceViewModel row = Row(harness);
            ExportLoudnessViewModel line = row.Loudness!;
            await UntilMeasuredAsync(harness);
            Capture("unchanged");
            string now = line.Current.Value;
            double lufs = double.Parse(now.Replace("現在 ", "").Replace(" LUFS", ""));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(row.Options.Select(option => (option.Text, option.Tip)), Is.EqualTo(new (string, string?)[]
                {
                    (Unchanged, null), ("-14", "動画配信サイト"), ("-16", "ポッドキャスト"), ("カスタム", null),
                }));
                Assert.That(lufs, Is.InRange(-34, -20));
                Assert.That((line.Change.Value, line.Limiting.Value), Is.EqualTo(("", "")));
                Assert.That(harness.Panel.Draft.Value.LoudnessTarget, Is.Null);
            }

            await harness.ChooseAsync("ラウドネス", "-14");
            Capture("video-sites");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(line.Current.Value, Is.EqualTo(now));
                Assert.That(double.Parse(line.Change.Value.Replace(" dB", "")), Is.EqualTo(-14 - lufs).Within(0.11));
                Assert.That(line.Limiting.Value, Does.Match(@"^ピークを最大\d+\.\d dB抑えます$"));
                Assert.That(line.IsCaution.Value, Is.True);
                Assert.That(harness.Panel.Draft.Value.LoudnessTarget, Is.EqualTo(new LoudnessTarget(-14)));
            }

            await harness.ChooseAsync("ラウドネス", "カスタム");
            var custom = (ExportTextFieldViewModel)row.Custom!;
            Assert.That(custom.Text.Value, Is.EqualTo("-23"));
            custom.Text.Value = "20";
            await harness.SettleAsync();
            custom.Text.Value = "loud";
            Capture("custom");
            Assert.That((custom.Text.Value, harness.Panel.Draft.Value.Loudness.Value), Is.EqualTo(("-20", -20)));

            harness.Panel.ShowDetails();
            var limit = (ExportTextFieldViewModel)harness.Panel.Details.Value!.Audio[^1];
            limit.Text.Value = "-2";
            Capture("details");
            Assert.That((limit.Name, limit.IsUsed.Value), Is.EqualTo(("ピークの上限", true)));
            Assert.That(harness.Panel.Draft.Value.LoudnessTarget, Is.EqualTo(new LoudnessTarget(-20, -2)));
            harness.Panel.ShowExport();

            // Each purpose keeps its own, and a picture without sound and a file for other software have none.
            await harness.SelectAsync(ExportPurpose.YouTube);
            Assert.That(harness.Panel.Draft.Value.LoudnessTarget, Is.Null);
            await harness.SelectAsync(ExportPurpose.Gif);
            Assert.That(harness.Panel.Choices.Any(choice => choice.Name == "ラウドネス"), Is.False);
            await harness.SelectAsync(ExportPurpose.Mp4);
            Assert.That(harness.Panel.Draft.Value.LoudnessTarget, Is.EqualTo(new LoudnessTarget(-20)));
        }
        finally
        {
            window.Close();
            harness.Panel.Close();
        }

        void Capture(string name)
        {
            HeadlessTestHelpers.Render(10);
            HeadlessCapture.SaveIfRequested(window, "ExportLoudness", name);
        }
    }

    [AvaloniaTest, SetUICulture("en-US")]
    public async Task The_file_gets_the_loudness_that_its_entry_has()
    {
        using ExportPanelHarness harness = await OpenAsync("loudness-export");
        AudioLoudnessMetrics? written = null;
        harness.Encoder.Encoding = async (_, samples) =>
        {
            var measurement = new AudioLoudnessMeasurement((int)samples.SampleRate, AudioChannelLayout.Stereo, new AudioLoudnessOptions());
            for (long position = 0; position < samples.SampleCount; position += 1024)
            {
                using AudioBuffer? block = await samples.ReadNextSamples(1024);
                measurement.Append(block!, (int)Math.Min(1024, samples.SampleCount - position));
            }

            written = measurement.Finish().Overall;
        };
        await harness.NameSoundAsync("market.mp3");
        await harness.ChooseAsync(ExportStrings.Loudness, "-16");
        harness.Panel.Export();
        await harness.WaitUntilIdleAsync();

        ExportJobViewModel job = harness.Panel.PastJobs.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(job.IsCompleted.Value, Is.True, job.Status.Value);
            Assert.That(written!.IntegratedLufs, Is.EqualTo(-16).Within(0.3));
            Assert.That(written.TruePeakDbtp, Is.LessThan(-0.95));
            Assert.That(job.Status.Value, Does.EndWith($"{written.IntegratedLufs:0.0} LUFS"));
            Assert.That(job.Item.Result, Is.EqualTo(OutputResult.FromJson(job.Item.Result!.ToJson())));
        }

        // The panel is set to something else in the meantime, and the entry still has its own.
        await harness.ChooseAsync(ExportStrings.Loudness, ExportStrings.Loudness_Unchanged);
        job.Edit();
        await harness.SettleAsync();
        Assert.That(harness.Panel.Draft.Value.LoudnessTarget, Is.EqualTo(new LoudnessTarget(-16)));
        harness.Panel.Close();
    }

    [AvaloniaTest]
    public async Task The_loudness_is_measured_again_once_the_model_that_isolates_voices_has_come()
    {
        using var host = new ElementPanelTests.VoiceModelHost();
        using ExportPanelHarness harness = await OpenAsync("loudness-voices");
        await UntilMeasuredAsync(harness);
        Task before = harness.Panel.Measuring;

        host.Service.Start();
        await HeadlessTestHelpers.WaitUntilAsync(() => host.Service.GetModelStatus().BytesDone > 0, TestLimits.Hang, "The download did not start.");
        Assert.That(harness.Panel.Measuring, Is.SameAs(before));
        host.Arrive();
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.Measuring != before, TestLimits.Hang, "The scene was not measured again.");
        await UntilMeasuredAsync(harness);
        harness.Panel.Close();
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public void Measuring_is_a_stage_of_its_own_in_the_queue()
        => Assert.That(ExportFormat.Progress(new OutputProgress(OutputStage.Measuring, 0.43)), Is.EqualTo("音声を測定中 43%"));

    private static ExportChoiceViewModel Row(ExportPanelHarness harness)
        => harness.Panel.Choices.Single(choice => choice.Name == ExportStrings.Loudness);

    private static Task UntilMeasuredAsync(ExportPanelHarness harness)
        => HeadlessTestHelpers.WaitUntilAsync(
            () => harness.Panel.Checking.IsCompleted && harness.Panel.Measuring.IsCompleted
                  && Row(harness).Loudness is { IsVisible.Value: true, Current.Value: { } text } && text.EndsWith("LUFS"),
            TestLimits.Hang, "The scene was not measured.");

    // A scene of a quiet voice with claps.
    private static async Task<ExportPanelHarness> OpenAsync(string name)
    {
        TestShell.EnsureDecoder<WaveDecoderInfo>();
        ExportPanelHarness harness = await ExportPanelHarness.OpenAsync(name, seconds: 6);
        harness.Panel.Close();
        string file = harness.PathOf("market.wav");
        WriteSound(file);
        await TestShell.AddElementAsync(
            harness.Editor,
            () =>
            {
                var source = new SoundSource();
                source.ReadFrom(new Uri(file));
                return new SourceSound { Source = { Value = source } };
            },
            MediaTime.Zero, MediaTime.FromSeconds(6));
        await harness.OpenPanelAsync();
        return harness;
    }

    private static void WriteSound(string file)
    {
        const int Length = Rate * 6;
        var random = new Random(7);
        using var writer = new BinaryWriter(File.Create(file));
        writer.Write("RIFF"u8);
        writer.Write(36 + (Length * 2));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(Rate);
        writer.Write(Rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(Length * 2);
        for (int i = 0; i < Length; i++)
        {
            double time = (double)i / Rate, sinceClap = time % 1.5;
            double sound = 0.05 * (0.35 + (0.65 * Math.Pow(Math.Sin(Math.PI * time * 2.3), 2))) * Math.Sin(2 * Math.PI * 330 * time);
            if (sinceClap < 0.05) sound += 0.65 * Math.Exp(-sinceClap / 0.01) * ((random.NextDouble() * 2) - 1);
            writer.Write((short)(sound * short.MaxValue));
        }
    }
}
