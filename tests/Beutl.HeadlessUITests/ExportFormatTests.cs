using Beutl.Editor.Components.OutputTab;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.ViewModels.Export;

namespace Beutl.HeadlessUITests;

[TestFixture]
[SetCulture("en-US")]
[SetUICulture("en-US")]
public sealed class ExportFormatTests
{
    [TestCase(0, "1 s")]
    [TestCase(0.2, "1 s")]
    [TestCase(1, "1 s")]
    [TestCase(59, "59 s")]
    [TestCase(59.2, "1 min")]
    [TestCase(60, "1 min")]
    [TestCase(61, "1 min 1 s")]
    [TestCase(599, "9 min 59 s")]
    [TestCase(600, "10 min")]
    [TestCase(601, "10 min")]
    [TestCase(5400, "90 min")]
    public void A_time_that_something_takes(double seconds, string text)
    {
        Assert.That(ExportFormat.Time(TimeSpan.FromSeconds(seconds)), Is.EqualTo(text));
    }

    [TestCase(0, false, "0:00")]
    [TestCase(5.34, false, "0:05")]
    [TestCase(5.34, true, "0:05.3")]
    [TestCase(65, false, "1:05")]
    [TestCase(59.96, true, "1:00.0")]
    [TestCase(3600, false, "1:00:00")]
    [TestCase(3725.4, true, "1:02:05")]
    public void The_length_of_a_video(double seconds, bool tenths, string text)
    {
        Assert.That(ExportFormat.Length(MediaTime.FromSeconds(seconds), tenths), Is.EqualTo(text));
    }

    [TestCase(0, "1 KB")]
    [TestCase(500_000, "500 KB")]
    [TestCase(999_000, "999 KB")]
    [TestCase(999_900, "1 MB")]
    [TestCase(1_000_000, "1 MB")]
    [TestCase(9_940_000, "9.9 MB")]
    [TestCase(10_000_000, "10 MB")]
    [TestCase(45_600_000, "46 MB")]
    [TestCase(100_000_000, "100 MB")]
    [TestCase(123_000_000, "120 MB")]
    [TestCase(994_000_000, "990 MB")]
    [TestCase(999_000_000, "1 GB")]
    [TestCase(1_000_000_000, "1 GB")]
    [TestCase(1_540_000_000, "1.5 GB")]
    public void A_size(double bytes, string text)
    {
        Assert.That(ExportFormat.Size(bytes), Is.EqualTo(text));
    }

    [TestCase(128_000, "128 kbps")]
    [TestCase(999_000, "999 kbps")]
    [TestCase(999_900, "1 Mbps")]
    [TestCase(1_000_000, "1 Mbps")]
    [TestCase(8_500_000, "8.5 Mbps")]
    [TestCase(10_000_000, "10 Mbps")]
    [TestCase(45_600_000, "46 Mbps")]
    public void A_bit_rate(double bitsPerSecond, string text)
    {
        Assert.That(ExportFormat.BitRate(bitsPerSecond), Is.EqualTo(text));
    }

    [TestCase(-1, "0%")]
    [TestCase(0, "0%")]
    [TestCase(0.009, "0%")]
    [TestCase(0.5, "50%")]
    [TestCase(0.999, "99%")]
    [TestCase(1, "100%")]
    [TestCase(2, "100%")]
    public void A_percentage_is_never_above_what_is_done(double ratio, string text)
    {
        Assert.That(ExportFormat.Percent(ratio), Is.EqualTo(text));
    }

    [Test]
    public void The_progress_of_an_export()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ExportFormat.Progress(new OutputProgress(OutputStage.Running, 0.42, TimeSpan.FromSeconds(65))),
                Is.EqualTo("42% · 1 min 5 s left"));
            Assert.That(ExportFormat.Progress(new OutputProgress(OutputStage.Running, 0.42)), Is.EqualTo("42%"));
            Assert.That(ExportFormat.Progress(new OutputProgress(OutputStage.Running)), Is.EqualTo("0%"));
            Assert.That(ExportFormat.Progress(new OutputProgress(OutputStage.Publishing, 1)), Is.EqualTo("Finishing…"));
            Assert.That(ExportFormat.Progress(new OutputProgress(OutputStage.Published)), Is.EqualTo("Finishing…"));
        });
    }

    [Test]
    public void When_something_ended()
    {
        DateTime today = DateTime.Today.AddHours(12);
        DateTime yesterday = today.AddDays(-1);
        DateTime older = today.AddDays(-2);

        Assert.Multiple(() =>
        {
            Assert.That(ExportFormat.Moment(today), Is.EqualTo($"Today {today:t}"));
            Assert.That(ExportFormat.Moment(yesterday), Is.EqualTo($"Yesterday {yesterday:t}"));
            Assert.That(ExportFormat.Moment(older), Is.EqualTo(older.ToString("g")));
        });
    }

    [TestCase(1, "Mono")]
    [TestCase(2, "Stereo")]
    [TestCase(4, "4 ch")]
    [TestCase(6, "5.1 surround")]
    [TestCase(8, "7.1 surround")]
    public void A_number_of_channels(int count, string text)
    {
        Assert.That(ExportFormat.Channels(count), Is.EqualTo(text));
    }

    [TestCase(VideoDynamicRange.Sdr, "SDR")]
    [TestCase(VideoDynamicRange.Hdr10, "HDR10 (PQ)")]
    [TestCase(VideoDynamicRange.Hlg, "HLG")]
    public void A_color(VideoDynamicRange range, string text)
    {
        Assert.That(ExportFormat.Color(range), Is.EqualTo(text));
    }

    [Test]
    [SetCulture("ja-JP")]
    [SetUICulture("ja-JP")]
    public void The_texts_are_in_the_language_of_the_user()
    {
        DateTime today = DateTime.Today.AddHours(12);

        Assert.Multiple(() =>
        {
            Assert.That(ExportFormat.Time(TimeSpan.FromSeconds(61)), Is.EqualTo("1分1秒"));
            Assert.That(ExportFormat.Time(TimeSpan.FromSeconds(59)), Is.EqualTo("59秒"));
            Assert.That(ExportFormat.Time(TimeSpan.FromMinutes(90)), Is.EqualTo("90分"));
            Assert.That(ExportFormat.About("10 MB"), Is.EqualTo("約10 MB"));
            Assert.That(ExportFormat.Separator, Is.EqualTo(" ・ "));
            Assert.That(ExportFormat.Moment(today), Is.EqualTo($"今日 {today:t}"));
            Assert.That(ExportFormat.Channels(1), Is.EqualTo("モノラル"));
            Assert.That(ExportFormat.Channels(6), Is.EqualTo("5.1サラウンド"));
        });
    }

    [TestCase("1440x1080", 1440, 1080)]
    [TestCase("1440X1080", 1440, 1080)]
    [TestCase(" 1440 × 1080 ", 1440, 1080)]
    [TestCase("1440, 1080", 1440, 1080)]
    [TestCase("1440 1080", 1440, 1080)]
    [TestCase("1441x1081", 1440, 1080)]
    [TestCase("16x16", 16, 16)]
    [TestCase("16384x16384", 16384, 16384)]
    public void A_typed_size_is_read_and_made_even(string text, int width, int height)
    {
        Assert.Multiple(() =>
        {
            Assert.That(ExportFieldText.TryReadSize(text, out PixelSize size), Is.True);
            Assert.That(size, Is.EqualTo(new PixelSize(width, height)));
        });
    }

    [TestCase("")]
    [TestCase("1440")]
    [TestCase("x1080")]
    [TestCase("1440x1080x2")]
    [TestCase("1440.5x1080")]
    [TestCase("-1440x1080")]
    [TestCase("large")]
    [TestCase("15x1080")]
    [TestCase("1080x15")]
    [TestCase("16385x1080")]
    [TestCase("1080x16385")]
    [TestCase("99999999999x1080")]
    public void A_size_that_no_encoder_takes_is_refused(string text)
    {
        Assert.That(ExportFieldText.TryReadSize(text, out _), Is.False);
    }

    [TestCase("2,5")]
    [TestCase("2.5")]
    [SetCulture("de-DE")]
    public void A_typed_number_may_have_the_comma_of_the_culture_or_a_point(string text)
    {
        Assert.Multiple(() =>
        {
            Assert.That(ExportFieldText.TryReadNumber(text, out double number), Is.True);
            Assert.That(number, Is.EqualTo(2.5));
        });
    }

    [TestCase("")]
    [TestCase("fast")]
    [TestCase("8 Mbps")]
    public void A_text_that_is_no_number_is_refused(string text)
    {
        Assert.That(ExportFieldText.TryReadNumber(text, out _), Is.False);
    }

    // What another computer is at, with the figures of that step.
    [TestCase(nameof(OutputStep.Preparing), null, 0, 0, null, "Preparing…")]
    [TestCase(nameof(OutputStep.Sending), 0.5, 42_000_000, 84_000_000, null, "Sending 42 / 84 MB")]
    [TestCase(nameof(OutputStep.Sending), 0.35, 1_200_000_000, 3_400_000_000, null, "Sending 1.2 / 3.4 GB")]
    [TestCase(nameof(OutputStep.Sending), 0.5, 6_000, 12_000, null, "Sending 6 / 12 KB")]
    [TestCase(nameof(OutputStep.Waiting), null, 0, 0, null, "Waiting")]
    [TestCase(nameof(OutputStep.Exporting), 0.43, 0, 0, 120, "43% · 2 min left")]
    [TestCase(nameof(OutputStep.Exporting), null, 0, 0, null, "0%")]
    [TestCase(nameof(OutputStep.Receiving), 0.62, 0, 0, null, "Receiving 62%")]
    public void What_another_computer_is_at(string step, double? ratio, long done, long total, double? remaining, string text)
    {
        var progress = new OutputStepProgress(Enum.Parse<OutputStep>(step), ratio, done, total);
        TimeSpan? rest = remaining is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

        // The whole is further on than the step, and only the bar shows it.
        Assert.That(ExportFormat.Progress(new OutputProgress(OutputStage.Running, 0.9, rest, progress)), Is.EqualTo(text));
        Assert.That(ExportFormat.Progress(new OutputProgress(OutputStage.Running, 0.9, rest, progress with { IsCutOff = true })), Is.EqualTo("Reconnecting…"));
    }

    [Test]
    public void An_export_that_was_made_while_Beutl_was_closed_is_done_and_on_its_way()
    {
        var progress = new OutputStepProgress(OutputStep.Receiving, 0.62) { WasMadeMeanwhile = true };

        Assert.That(ExportFormat.Progress(new OutputProgress(OutputStage.Running, 0.96, null, progress)), Is.EqualTo("Export Completed · Receiving 62%"));
    }
}
