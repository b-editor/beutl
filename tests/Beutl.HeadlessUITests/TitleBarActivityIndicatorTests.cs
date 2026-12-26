using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class TitleBarActivityIndicatorTests
{
    private const double Turn = TitleBarActivityIndicator.TurnSeconds;

    [AvaloniaTest]
    public void Running_tasks_take_turns_in_order()
    {
        var indicator = new TitleBarActivityIndicator
        {
            Activities = TitleBarActivities.Startup | TitleBarActivities.Output | TitleBarActivities.Agent,
        };

        indicator.Advance(0);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Output));
        indicator.Advance(Turn - 0.1);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Output));
        // Each turn is checked a little after it is due, as a frame would see it.
        indicator.Advance(Turn + 0.01);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Agent));
        indicator.Advance((2 * Turn) + 0.02);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Startup));
        indicator.Advance((3 * Turn) + 0.03);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Output));
    }

    [AvaloniaTest]
    public void An_installation_takes_its_turn_after_the_update_with_its_own_progress()
    {
        var indicator = new TitleBarActivityIndicator
        {
            Activities = TitleBarActivities.Update | TitleBarActivities.Install | TitleBarActivities.Agent,
            UpdateProgress = 0.9,
            InstallProgress = 0.2,
        };

        indicator.Advance(0);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Update));
        indicator.Advance(Turn + 0.01);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Install));
        indicator.Advance((2 * Turn) + 0.02);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Agent));
    }

    [AvaloniaTest]
    public void A_task_that_ends_hands_over_at_once_and_the_idle_icon_stops_the_frames()
    {
        var indicator = new TitleBarActivityIndicator
        {
            Activities = TitleBarActivities.Output | TitleBarActivities.Agent,
        };
        indicator.Advance(0);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Output));

        indicator.Activities = TitleBarActivities.Agent;
        indicator.Advance(0.5);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Agent));

        indicator.Activities = TitleBarActivities.None;
        indicator.Advance(1);
        Assert.Multiple(() =>
        {
            Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.None));
            Assert.That(indicator.NeedsFrames, Is.True, "the last task still fades out");
        });

        indicator.Advance(1 + TitleBarActivityIndicator.FadeSeconds);
        Assert.That(indicator.NeedsFrames, Is.False);
    }

    [AvaloniaTest]
    public void A_task_that_ends_passes_its_turn_to_the_one_after_it()
    {
        var indicator = new TitleBarActivityIndicator
        {
            Activities = TitleBarActivities.Output | TitleBarActivities.Update | TitleBarActivities.Agent,
        };
        indicator.Advance(0);
        indicator.Advance(Turn + 0.01);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Update));

        indicator.Activities = TitleBarActivities.Output | TitleBarActivities.Agent;
        indicator.Advance(Turn + 0.5);
        Assert.That(indicator.Shown, Is.EqualTo(TitleBarActivities.Agent), "output already had its turn");
    }

    [AvaloniaTest]
    public void A_task_that_ends_fades_out_as_it_last_looked(
        [Values(TitleBarActivities.Update, TitleBarActivities.Output)] TitleBarActivities kind
    )
    {
        // Both install or are half exported; then one ends the way the app reports it, clearing that with the activity.
        TitleBarActivityIndicator[] indicators = [CreateIndicator(kind, 0.5), CreateIndicator(kind, 0.5)];
        foreach (TitleBarActivityIndicator indicator in indicators)
            indicator.IsUpdateInstalling = true;

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.AddRange(indicators.Select(Cell));
        var window = new Window
        {
            Width = 64,
            Height = 32,
            RequestedThemeVariant = ThemeVariant.Dark,
            Content = row,
        };
        try
        {
            window.Show();
            RunTo(indicators, _ => 0);
            RunTo(indicators, _ => 1);

            indicators[0].Activities = TitleBarActivities.None;
            indicators[0].IsUpdateInstalling = false;
            indicators[0].UpdateProgress = null;
            indicators[0].OutputProgress = null;
            indicators[1].Activities = TitleBarActivities.None;
            RunTo(indicators, _ => 1 + (TitleBarActivityIndicator.FadeSeconds / 2));

            var frame = HeadlessTestHelpers.CaptureFramePixels(window);
            Assert.That(
                Crop(frame, new PixelRect(0, 0, 32, 32)),
                Is.EqualTo(Crop(frame, new PixelRect(32, 0, 32, 32))),
                "the fading task should still show the gear or the lit dots"
            );
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Each_task_draws_its_own_picture()
    {
        (string Name, TitleBarActivities Activities, double? Progress, bool Installing)[] states =
        [
            ("idle", TitleBarActivities.None, null, false),
            ("startup", TitleBarActivities.Startup, null, false),
            ("output", TitleBarActivities.Output, null, false),
            ("output at 40%", TitleBarActivities.Output, 0.4, false),
            ("agent", TitleBarActivities.Agent, null, false),
            ("download of unknown size", TitleBarActivities.Update, null, false),
            ("download at 40%", TitleBarActivities.Update, 0.4, false),
            ("install", TitleBarActivities.Update, null, true),
            ("installation of unknown size", TitleBarActivities.Install, null, false),
            ("installation at 40%", TitleBarActivities.Install, 0.4, false),
        ];
        var indicators = states
            .Select(state =>
            {
                TitleBarActivityIndicator indicator = CreateIndicator(state.Activities, state.Progress);
                indicator.IsUpdateInstalling = state.Installing;
                return indicator;
            })
            .ToArray();
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.AddRange(indicators.Select(Cell));
        var window = new Window
        {
            Width = 32 * states.Length,
            Height = 32,
            RequestedThemeVariant = ThemeVariant.Dark,
            Content = row,
        };
        try
        {
            window.Show();
            RunTo(indicators, _ => 0);
            RunTo(indicators, _ => 0.9);

            var frame = HeadlessTestHelpers.CaptureFramePixels(window);
            byte[][] pictures = Enumerable
                .Range(0, states.Length)
                .Select(i => Crop(frame, new PixelRect(i * 32, 0, 32, 32)))
                .ToArray();
            for (int i = 0; i < pictures.Length; i++)
            {
                for (int j = i + 1; j < pictures.Length; j++)
                {
                    Assert.That(
                        pictures[i],
                        Is.Not.EqualTo(pictures[j]),
                        $"{states[i].Name} and {states[j].Name} look the same"
                    );
                }
            }
        }
        finally
        {
            window.Close();
        }

        if (Environment.GetEnvironmentVariable("BEUTL_TITLEBAR_CAPTURE") is { } directory)
        {
            foreach (ThemeVariant theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                foreach (double scale in new[] { 1d, 4d })
                    CaptureSheet(directory, theme, scale);
            }
        }
    }

    // The dot after the lit ones beats, from nothing at the start to as bright as they are.
    [AvaloniaTest]
    public void The_lit_dots_are_the_exported_share([Values(0, 0.03, 0.5, 0.98, 1)] double progress)
    {
        // The theme's accent is the system's, which can be close to the gray of the track.
        var indicator = new TitleBarActivityIndicator
        {
            Activities = TitleBarActivities.Output,
            OutputProgress = progress,
            Accent = Brushes.Blue,
        };
        var window = new Window
        {
            Width = 32,
            Height = 32,
            RequestedThemeVariant = ThemeVariant.Dark,
            Content = Cell(indicator),
        };
        try
        {
            window.Show();
            window.SetRenderScaling(4);
            int lit = Math.Min((int)(progress * 16), 15);
            RunTo([indicator], _ => 0);
            // Past the fade from the idle icon.
            RunTo([indicator], _ => 1.6);
            Assert.That(CountLitDots(window), Is.EqualTo(lit));

            RunTo([indicator], _ => 2.4);
            Assert.That(CountLitDots(window), Is.EqualTo(lit + 1));
        }
        finally
        {
            window.Close();
        }
    }

    // How many dots are as bright as a lit one, up to the first that is not.
    private static int CountLitDots(Window window)
    {
        var (pixels, rowBytes, _) = HeadlessTestHelpers.CaptureFramePixels(window);
        return Enumerable
            .Range(0, 16)
            .TakeWhile(i =>
            {
                int x = (int)((7 + 2.25 + (4.5 * (i % 4))) * 4);
                int y = (int)((7 + 2.25 + (4.5 * (i / 4))) * 4);
                int offset = (y * rowBytes) + (x * 4);
                // Blue and red are the first and the third byte, in an order that depends on the frame's format.
                return Math.Abs(pixels[offset] - pixels[offset + 2]) > 200;
            })
            .Count();
    }

    // A sheet of moments for eyeballing the animations: a row per state, a column per moment.
    private static void CaptureSheet(string directory, ThemeVariant theme, double scale)
    {
        (
            string Name,
            TitleBarActivities Activities,
            double? Progress,
            bool Installing,
            double Start,
            double Step
        )[] rows =
        [
            ("idle", TitleBarActivities.None, null, false, 0.5, 0.2),
            ("startup", TitleBarActivities.Startup, null, false, 0.5, 0.2),
            ("output", TitleBarActivities.Output, null, false, 0.5, 0.33),
            ("output-40", TitleBarActivities.Output, 0.4, false, 0.5, 0.2),
            ("output-100", TitleBarActivities.Output, 1, false, 0.5, 0.2),
            ("agent", TitleBarActivities.Agent, null, false, 0.5, 0.2),
            ("update", TitleBarActivities.Update, null, false, 0.5, 0.15),
            ("update-40", TitleBarActivities.Update, 0.4, false, 0.5, 0.2),
            ("installing", TitleBarActivities.Update, null, true, 0.5, 0.2),
            ("package", TitleBarActivities.Install, null, false, 0.5, 0.15),
            ("package-40", TitleBarActivities.Install, 0.4, false, 0.5, 0.2),
            ("package-85", TitleBarActivities.Install, 0.85, false, 0.5, 0.2),
            ("handover", TitleBarActivities.Output | TitleBarActivities.Agent, null, false, Turn - 0.1, 0.06),
        ];
        const int columns = 8;
        var cells = new List<(TitleBarActivityIndicator Indicator, double Time)>();
        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions(string.Join(",", rows.Select(_ => "32"))),
            ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("32", columns))),
        };
        for (int r = 0; r < rows.Length; r++)
        {
            for (int c = 0; c < columns; c++)
            {
                var row = rows[r];
                TitleBarActivityIndicator indicator = CreateIndicator(row.Activities, row.Progress);
                indicator.IsUpdateInstalling = row.Installing;
                Border cell = Cell(indicator);
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
                cells.Add((indicator, row.Start + (c * row.Step)));
            }
        }

        var window = new Window
        {
            Width = columns * 32 * scale,
            Height = rows.Length * 32 * scale,
            RequestedThemeVariant = theme,
            Content = new LayoutTransformControl { LayoutTransform = new ScaleTransform(scale, scale), Child = grid },
        };
        try
        {
            window.Show();
            TitleBarActivityIndicator[] indicators = cells.Select(cell => cell.Indicator).ToArray();
            RunTo(indicators, _ => 0);
            RunTo(indicators, i => Math.Min(cells[i].Time, Turn));
            RunTo(indicators, i => cells[i].Time);
            using var frame = window.CaptureRenderedFrame();
            frame!.Save(
                Path.Combine(directory, $"titlebar-activity-{theme}-{scale}x.png"),
                Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default
            );
        }
        finally
        {
            window.Close();
        }
    }

    private static TitleBarActivityIndicator CreateIndicator(TitleBarActivities activities, double? progress)
    {
        var indicator = new TitleBarActivityIndicator
        {
            Activities = activities,
            OutputProgress = progress,
            UpdateProgress = progress,
            InstallProgress = progress,
        };
        indicator.Bind(
            TitleBarActivityIndicator.AccentProperty,
            indicator.GetResourceObservable("AccentFillColorDefaultBrush")
        );
        indicator.Bind(
            TitleBarActivityIndicator.AccentLineProperty,
            indicator.GetResourceObservable("AccentTextFillColorPrimaryBrush")
        );
        return indicator;
    }

    private static Border Cell(TitleBarActivityIndicator indicator)
    {
        return new Border
        {
            Width = 32,
            Height = 32,
            Child = indicator,
        };
    }

    // Puts every indicator on its own clock and lets a frame draw it.
    private static void RunTo(TitleBarActivityIndicator[] indicators, Func<int, double> time)
    {
        for (int i = 0; i < indicators.Length; i++)
            indicators[i].FixedTime = time(i);

        HeadlessTestHelpers.Render(2);
    }

    private static byte[] Crop((byte[] Pixels, int RowBytes, PixelSize Size) frame, PixelRect rect)
    {
        var bytes = new byte[rect.Width * rect.Height * 4];
        for (int y = 0; y < rect.Height; y++)
        {
            Array.Copy(
                frame.Pixels,
                ((rect.Y + y) * frame.RowBytes) + (rect.X * 4),
                bytes,
                y * rect.Width * 4,
                rect.Width * 4
            );
        }

        return bytes;
    }
}
