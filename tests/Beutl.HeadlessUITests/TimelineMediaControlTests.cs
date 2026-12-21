using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Engine;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class TimelineMediaControlTests
{
    [AvaloniaTest]
    public void Controls_InheritSharedTimelineMediaControlBase()
    {
        Assert.Multiple(() =>
        {
            Assert.That(typeof(ThumbnailStripControl).BaseType, Is.EqualTo(typeof(TimelineMediaControl)));
            Assert.That(typeof(WaveformControl).BaseType, Is.EqualTo(typeof(TimelineMediaControl)));
        });
    }

    [AvaloniaTest]
    public void ThumbnailStripControl_NotifiesVisibleRange_OnLayoutCountAndPreviewChanges()
    {
        var strip = new ThumbnailStripControl();
        Window window = ShowContent(strip);
        try
        {
            var ranges = new List<(int Start, int End)>();
            strip.VisibleRangeChanged += (start, end) => ranges.Add((start, end));

            strip.ThumbnailCount = 100;
            strip.ContentWidth = 400;
            strip.ContentOffsetX = -100;
            strip.ContentOffsetX = 0;
            strip.IsPreviewActive = true;

            Assert.That(ranges, Is.EqualTo(new[]
            {
                (0, 99),
                (0, 52),
                (23, 77),
                (0, 52),
                (-2, 52),
            }));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void WaveformControl_NotifiesVisibleRange_OnLayoutCountAndPreviewChanges()
    {
        var waveform = new WaveformControl();
        Window window = ShowContent(waveform);
        try
        {
            var ranges = new List<(int Start, int End)>();
            waveform.VisibleRangeChanged += (start, end) => ranges.Add((start, end));

            waveform.ChunkCount = 100;
            waveform.ContentWidth = 400;
            waveform.ContentOffsetX = -100;
            waveform.ContentOffsetX = 0;
            waveform.IsPreviewActive = true;

            Assert.That(ranges, Is.EqualTo(new[]
            {
                (0, 99),
                (0, 66),
                (9, 91),
                (0, 66),
                (-16, 66),
            }));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void WaveformControl_ReNotifiesTheSameRangeOnPreviewToggle_WhileThumbnailStripDoesNot()
    {
        var strip = new ThumbnailStripControl
        {
            ThumbnailCount = 1000,
            ContentWidth = 2000,
            ContentOffsetX = -800,
        };
        Window stripWindow = ShowContent(strip);
        try
        {
            var ranges = new List<(int Start, int End)>();
            strip.VisibleRangeChanged += (start, end) => ranges.Add((start, end));
            Assert.That(strip.GetVisibleRange(), Is.EqualTo((398, 502)));

            strip.IsPreviewActive = true;

            Assert.Multiple(() =>
            {
                Assert.That(ranges, Is.Empty,
                    "ThumbnailStripControl does not reset its last notified range when preview state changes.");
                Assert.That(strip.GetVisibleRange(), Is.EqualTo((398, 502)));
            });
        }
        finally
        {
            stripWindow.Close();
        }

        var waveform = new WaveformControl
        {
            ChunkCount = 1000,
            ContentWidth = 2000,
            ContentOffsetX = -800,
        };
        Window waveformWindow = ShowContent(waveform);
        try
        {
            var ranges = new List<(int Start, int End)>();
            waveform.VisibleRangeChanged += (start, end) => ranges.Add((start, end));
            Assert.That(waveform.GetVisibleRange(), Is.EqualTo((384, 516)));

            waveform.IsPreviewActive = true;

            Assert.Multiple(() =>
            {
                Assert.That(ranges, Is.EqualTo(new[] { (384, 516) }),
                    "WaveformControl resets its last notified range when preview state changes.");
                Assert.That(waveform.GetVisibleRange(), Is.EqualTo((384, 516)));
            });
        }
        finally
        {
            waveformWindow.Close();
        }
    }

    [AvaloniaTest]
    public void Detaching_ClearsThumbnailsAndChunks()
    {
        var strip = new ThumbnailStripControl { ThumbnailCount = 4 };
        Window stripWindow = ShowContent(strip);
        try
        {
            strip.SetThumbnails([(0, null)]);
            Assert.That(strip.TryGetThumbnail(0, out _), Is.True);

            stripWindow.Content = null;
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(strip.TryGetThumbnail(0, out _), Is.False);
                Assert.That(strip.GetMissingIndices(0, 0), Is.EqualTo(new[] { 0 }));
            });
        }
        finally
        {
            stripWindow.Close();
        }

        var waveform = new WaveformControl { ChunkCount = 4 };
        Window waveformWindow = ShowContent(waveform);
        try
        {
            waveform.SetChunks([new WaveformChunk(0, -0.5f, 0.5f)]);
            Assert.That(waveform.TryGetChunk(0, out _), Is.True);

            waveformWindow.Content = null;
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(waveform.TryGetChunk(0, out _), Is.False);
                Assert.That(waveform.GetMissingIndices(0, 0), Is.EqualTo(new[] { 0 }));
            });
        }
        finally
        {
            waveformWindow.Close();
        }
    }

    private static Window ShowContent(Control content)
    {
        var window = new Window
        {
            Width = 200,
            Height = 40,
            Content = content,
        };
        window.Show();
        HeadlessTestHelpers.Render(2);
        return window;
    }
}
