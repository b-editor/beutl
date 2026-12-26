using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media.Encoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Tools;
using Beutl.Views.Tools;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// An export runs from a snapshot of the scene and leaves the window free, so the tab is where it is followed and stopped.
[TestFixture]
[NonParallelizable]
public sealed class OutputViewProgressTests
{
    [AvaloniaTest]
    public async Task The_tab_starts_an_export_and_can_cancel_it()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-progress");
        using var output = new OutputViewModel(editor);
        var execution = new PendingExecution();
        var view = new OutputView(execution) { DataContext = output };
        var window = new Window
        {
            Content = view,
            Width = 650,
            Height = 720,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Button encode = ButtonWith(view, Strings.Encode);
            Button cancel = ButtonWith(view, Strings.Cancel);
            Assert.That(cancel.IsVisible, Is.False);

            encode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(execution.IsRunning.Value, Is.True);
                Assert.That(encode.IsVisible, Is.False);
                Assert.That(cancel.IsVisible, Is.True);
            });

            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render();

            Assert.That(execution.IsRunning.Value, Is.False);
            Assert.That(encode.IsVisible, Is.True);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_figures_of_a_run_appear_when_it_starts_and_stay_after_it()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-figures");
        using var output = new OutputViewModel(editor);
        var view = new OutputView(new PendingExecution()) { DataContext = output };
        var window = new Window
        {
            Content = view,
            Width = 650,
            Height = 720,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(FiguresOf(view).IsEffectivelyVisible, Is.False);
            Assert.That(BarOf(view).IsEffectivelyVisible, Is.False);

            output.HasProgress.Value = true;
            output.ProgressText.Value = Strings.Encoding;
            output.ProgressMax.Value = 100;
            output.ProgressValue.Value = 40;
            output.Elapsed.Value = "00:00:12";
            output.Eta.Value = "00:00:18";
            output.FrameProgressText.Value = "720 / 1800";
            output.CurrentSize.Value = "24 MB";
            output.EstimatedSize.Value = "60 MB";
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(window, nameof(OutputViewProgressTests), "running");

            Assert.That(FiguresOf(view).IsEffectivelyVisible, Is.True);
            Assert.That(BarOf(view).IsEffectivelyVisible, Is.True);
            Assert.That(
                ShownFigures(view),
                Is.SupersetOf(new[] { "00:00:12", "00:00:18", "720 / 1800", "24 MB", "60 MB" })
            );
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_figures_stay_after_a_run_has_finished()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-figures-after");
        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("output-figures-after"), "out.mp4");
        output.SelectedEncoder.Value = new OneFileEncoder();
        var view = new OutputView(new PendingExecution()) { DataContext = output };
        var window = new Window
        {
            Content = view,
            Width = 650,
            Height = 720,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            await output.RunAsync(CancellationToken.None);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(output.DestinationFile.Value), Is.True);
                Assert.That(FiguresOf(view).IsEffectivelyVisible, Is.True);
                Assert.That(ShownFigures(view), Does.Contain(output.Elapsed.Value));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A scene that starts between two frames is exported from the nearest frame, and the figures count that (#6258).
    // At 30 fps the scene runs from 0.7 frames after frame 0 to 0.4 frames after frame 10, so it holds frames 1 to 9. At
    // 59 fps, where a frame is not a whole number of flicks, it runs from frame 14.7 to 29.5 and holds frames 15 to 29.
    [AvaloniaTest]
    [TestCase(30, 16_464_000, 244_608_000, 1, 9)]
    [TestCase(59, 175_802_034, 352_800_000, 15, 15)]
    public async Task The_figures_count_the_frames_exported_from_a_start_between_frames(
        int sceneRate,
        long startFlicks,
        long endFlicks,
        int firstFrame,
        int frames
    )
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-start");
        var rate = new Rational(sceneRate);
        var start = new MediaTime(startFlicks);
        editor.Scene.FrameRate.Value = rate;
        editor.Scene.Start.Value = start;
        editor.Scene.Duration.Value = new MediaTime(endFlicks) - start;
        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("output-start"), "out.mp4");
        output.SelectedEncoder.Value = new OneFileEncoder();

        await output.RunAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(output.FrameProgressText.Value, Is.EqualTo($"{frames} / {frames}"));
            // The seconds of picture and of sound, from the first frame to the end of the scene.
            double seconds = (new MediaTime(endFlicks) - MediaTime.FromFrames(firstFrame, rate)).ToSeconds();
            Assert.That(output.ProgressMax.Value, Is.EqualTo(seconds * 2).Within(1e-9));
        });
    }

    // Cancel has to appear under the pointer that has just pressed Export, whatever the figures do below it.
    [AvaloniaTest]
    public async Task Starting_an_export_leaves_the_button_under_the_pointer()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-button");
        using var output = new OutputViewModel(editor);
        var view = new OutputView(new PendingExecution()) { DataContext = output };
        var window = new Window
        {
            Content = view,
            Width = 650,
            Height = 720,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Button encode = ButtonWith(view, Strings.Encode);
            Button cancel = ButtonWith(view, Strings.Cancel);
            Point pointer = encode
                .TranslatePoint(new Point(encode.Bounds.Width / 2, encode.Bounds.Height / 2), window)!
                .Value;

            encode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            output.HasProgress.Value = true;
            HeadlessTestHelpers.Render();

            Assert.That(new Rect(cancel.Bounds.Size).Contains(window.TranslatePoint(pointer, cancel)!.Value), Is.True);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_progress_lines_up_with_the_form_below_it()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-alignment");
        using var output = new OutputViewModel(editor);
        var view = new OutputView(new PendingExecution()) { DataContext = output };
        var window = new Window
        {
            Content = view,
            Width = 650,
            Height = 720,
        };
        try
        {
            window.Show();
            output.HasProgress.Value = true;
            HeadlessTestHelpers.Render();
            TextBox destination = view.GetVisualDescendants().OfType<TextBox>().First();
            TextBlock formLabel = view.GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(text => text.Text == Strings.DestinationToSaveTo);
            TextBlock figureLabel = FiguresOf(view)
                .Children.OfType<TextBlock>()
                .Single(text => text.Text == Strings.ElapsedTime);
            TextBlock figure = FiguresOf(view)
                .Children.OfType<TextBlock>()
                .Single(text => text.Text == output.Elapsed.Value);

            Assert.Multiple(() =>
            {
                Assert.That(Left(figureLabel), Is.EqualTo(Left(formLabel)).Within(0.5));
                Assert.That(Left(BarOf(view)), Is.EqualTo(Left(formLabel)).Within(0.5));
                Assert.That(Left(figure), Is.EqualTo(Left(destination)).Within(0.5));
                Assert.That(Right(BarOf(view)), Is.EqualTo(Right(destination)).Within(0.5));
                Assert.That(Right(ButtonWith(view, Strings.Encode)), Is.EqualTo(Right(destination)).Within(0.5));
            });

            double Left(Control control) => control.TranslatePoint(default, view)!.Value.X;
            double Right(Control control) => Left(control) + control.Bounds.Width;
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_new_run_starts_from_an_empty_bar()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-new-run");
        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("output-new-run"), "out.mp4");
        double? barAtStart = null;
        output.SelectedEncoder.Value = new OneFileEncoder(() => barAtStart = output.ProgressValue.Value);
        output.ProgressValue.Value = 100;

        await output.RunAsync(CancellationToken.None);

        Assert.That(barAtStart, Is.Zero);
    }

    // The figures stay after a run, so one that stopped must neither read as a button nor promise an end.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_run_that_stopped_says_so_and_estimates_nothing(bool cancelled)
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-stopped");
        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("output-stopped"), "out.mp4");
        using var cancellation = new CancellationTokenSource();
        output.SelectedEncoder.Value = new OneFileEncoder(() =>
        {
            output.Eta.Value = "00:00:18";
            output.EstimatedSize.Value = "60 MB";
            if (cancelled)
                cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The encoder failed.");
        });

        Exception? stopped = null;
        try
        {
            await output.RunAsync(cancellation.Token);
        }
        catch (Exception ex)
        {
            stopped = ex;
        }

        Assert.Multiple(() =>
        {
            Assert.That(
                stopped,
                cancelled ? Is.InstanceOf<OperationCanceledException>() : Is.InstanceOf<InvalidOperationException>()
            );
            Assert.That(
                output.ProgressText.Value,
                Is.EqualTo(cancelled ? MessageStrings.Canceled : "The encoder failed.")
            );
            Assert.That(output.Eta.Value, Is.EqualTo("--:--:--"));
            Assert.That(output.EstimatedSize.Value, Is.EqualTo("-- MB"));
        });
    }

    // An encoder goes on writing after its last sample, so the last sample's sizes are not the file's.
    [AvaloniaTest]
    public async Task A_finished_run_shows_the_size_of_its_file()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-finished");
        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("output-finished"), "out.mp4");
        output.SelectedEncoder.Value = new OneFileEncoder(() =>
        {
            output.CurrentSize.Value = "1.0 MB";
            output.EstimatedSize.Value = "2.0 MB";
        });

        await output.RunAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(output.CurrentSize.Value, Is.EqualTo($"{OneFileController.FileLength / 1024.0:0.0} KB"));
            Assert.That(output.EstimatedSize.Value, Is.EqualTo(output.CurrentSize.Value));
        });
    }

    // A run stopped before it starts wrote nothing, so the figures of the one before must not read as its own.
    [AvaloniaTest]
    public async Task A_run_stopped_by_a_missing_file_hides_the_figures_of_the_last_one()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("output-missing");
        string workspace = TestShell.NewWorkspace("output-missing");
        await TestShell.AddElementAsync(
            editor,
            () =>
            {
                var source = new VideoSource();
                source.ReadFrom(new Uri(Path.Combine(workspace, "missing.mov")));
                var video = new Graphics.SourceVideo();
                video.Source.Value = source;
                return video;
            },
            MediaTime.Zero,
            MediaTime.FromSeconds(1)
        );
        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(workspace, "out.mp4");
        output.SelectedEncoder.Value = new OneFileEncoder();
        output.HasProgress.Value = true;

        Exception? stopped = null;
        try
        {
            await output.RunAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            stopped = ex;
        }

        Assert.Multiple(() =>
        {
            Assert.That(stopped, Is.Not.Null);
            Assert.That(output.HasProgress.Value, Is.False);
        });
    }

    // Closing the scene or the Output tab leaves the run going, and then nothing else shows it.
    [AvaloniaTest]
    public async Task The_status_shows_how_far_a_run_is_and_can_stop_it([Values] bool tabClosed)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "output-status",
            duration: MediaTime.FromSeconds(1)
        );
        var encoder = new HeldEncoder();
        using OutputProfileItem profile = CreateHeldProfile(editor, encoder);

        Assert.That(profile.TryStart(out Task? run), Is.True);
        await encoder.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (tabClosed)
            profile.Dispose();
        HeadlessTestHelpers.Settle();
        RunningOutputViewModel row = TestShell.MainViewModel.Status.RunningOutputs.Single();
        Assert.Multiple(() =>
        {
            Assert.That(row.Title, Is.EqualTo($"{Path.GetFileName(scene.Uri!.LocalPath)} - Held"));
            Assert.That(row.Status.Value, Is.EqualTo($"{0.5:P0}"));
            Assert.That(TestShell.MainViewModel.Status.OutputProgress.Value, Is.EqualTo(0.5).Within(0.001));
        });

        row.Stop();
        await Task.WhenAny(run!).WaitAsync(TimeSpan.FromSeconds(10));
        HeadlessTestHelpers.Settle();

        Assert.That(run!.IsCanceled, Is.True);
        Assert.That(TestShell.MainViewModel.Status.RunningOutputs, Is.Empty);
    }

    // A long image sequence takes a while to publish, so a run can still be stopped then.
    [AvaloniaTest]
    public async Task A_run_is_publishing_once_everything_is_encoded([Values] bool stopped)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "output-publishing",
            duration: MediaTime.FromSeconds(1)
        );
        var encoder = new HeldEncoder();
        encoder.Release.SetResult();
        using OutputProfileItem profile = CreateHeldProfile(editor, encoder);
        IRunningOutput output = profile;
        var progress = new List<OutputProgress>();
        using IDisposable subscription = output.Progress.Subscribe(current =>
        {
            progress.Add(current);
            if (stopped && current.Stage == OutputStage.Publishing)
                output.StopWithItsRun();
        });

        Assert.That(profile.TryStart(out Task? run), Is.True);
        await Task.WhenAny(run!).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(
                progress.Select(current => (current.Stage, $"{current.Ratio:0.00}")),
                Is.EqualTo(
                    new[]
                    {
                        (OutputStage.Waiting, ""),
                        (OutputStage.Running, ""),
                        (OutputStage.Running, "0.50"),
                        (OutputStage.Publishing, "1.00"),
                    }
                )
            );
            Assert.That(run!.IsCanceled, Is.EqualTo(stopped));
            Assert.That(File.Exists(((OutputViewModel)profile.Context).DestinationFile.Value), Is.EqualTo(!stopped));
        });
    }

    private static OutputProfileItem CreateHeldProfile(EditViewModel editor, HeldEncoder encoder)
    {
        var output = new OutputViewModel(editor);
        output.Name.Value = "Held";
        output.DestinationFile.Value = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "out.held");
        output.SelectedEncoder.Value = encoder;
        return new OutputProfileItem(output, editor, TestShell.Editor.ActiveWorkspace.Value);
    }

    private static ProgressBar BarOf(OutputView view) => view.GetVisualDescendants().OfType<ProgressBar>().Single();

    private static Button ButtonWith(OutputView view, string text) =>
        view.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, text));

    private static IEnumerable<string?> ShownFigures(OutputView view) =>
        FiguresOf(view).GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text);

    private sealed class OneFileEncoder(Action? encoding = null) : ControllableEncodingExtension
    {
        public override IEnumerable<string> SupportExtensions()
        {
            yield return ".mp4";
        }

        public override EncodingController CreateController(string file) => new OneFileController(file, encoding);
    }

    private sealed class OneFileController(string outputFile, Action? encoding) : EncodingController(outputFile)
    {
        public const int FileLength = 2048;

        public override VideoEncoderSettings VideoSettings { get; } = new();

        public override AudioEncoderSettings AudioSettings { get; } = new();

        public override async ValueTask Encode(
            IFrameProvider frameProvider,
            ISampleProvider sampleProvider,
            CancellationToken cancellationToken
        )
        {
            encoding?.Invoke();
            await File.WriteAllBytesAsync(OutputFile, new byte[FileLength], cancellationToken);
        }
    }

    private static Grid FiguresOf(OutputView view) =>
        view.GetVisualDescendants()
            .OfType<Grid>()
            .Single(grid => grid.RowDefinitions.Count == 4 && grid.ColumnDefinitions.Count == 3);

    private sealed class PendingExecution : IOutputExecutionController
    {
        private readonly ReactivePropertySlim<bool> _isRunning = new();
        private TaskCompletionSource? _completion;

        public IReadOnlyReactiveProperty<bool> IsRunning => _isRunning;

        public bool TryStart([NotNullWhen(true)] out Task? execution)
        {
            _completion = new TaskCompletionSource();
            _isRunning.Value = true;
            execution = _completion.Task;
            return true;
        }

        public void Cancel()
        {
            _isRunning.Value = false;
            _completion?.TrySetCanceled();
        }
    }
}
