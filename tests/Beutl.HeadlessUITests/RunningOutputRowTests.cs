using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Language;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// What the title bar's status and the Agent tab say of a running export.
[TestFixture]
public sealed class RunningOutputRowTests
{
    [AvaloniaTest]
    public void A_row_says_how_far_its_export_is()
    {
        var output = new TestRunningOutput("teaser.mp4");
        using var row = new RunningOutputViewModel(output);
        string exporting = string.Format(AgentStrings.ExportingFile, "teaser.mp4");
        Assert.Multiple(() =>
        {
            AssertRow(new OutputProgress(OutputStage.Waiting), "teaser.mp4", Strings.Output_Waiting, 0);
            AssertRow(new OutputProgress(OutputStage.Running), exporting, null, ratio: null);
            AssertRow(new OutputProgress(OutputStage.Running, 0.005), exporting, $"{0:P0}", 0.005);
            AssertRow(
                new OutputProgress(OutputStage.Running, 0.43, TimeSpan.FromSeconds(30.2)),
                exporting,
                Left(0.43, "0:31"),
                0.43
            );
            AssertRow(
                new OutputProgress(OutputStage.Running, 0.5, TimeSpan.FromSeconds(3725)),
                exporting,
                Left(0.5, "1:02:05"),
                0.5
            );
            AssertRow(
                new OutputProgress(OutputStage.Running, 0.02, TimeSpan.FromHours(30)),
                exporting,
                Left(0.02, "30:00:00"),
                0.02
            );
            AssertRow(
                new OutputProgress(OutputStage.Running, 0.999, TimeSpan.Zero),
                exporting,
                Left(0.99, "0:01"),
                0.999
            );
            AssertRow(new OutputProgress(OutputStage.Publishing, 1), exporting, Strings.Output_Finishing, 1);
            AssertRow(
                new OutputProgress(OutputStage.Published, 1),
                exporting,
                Strings.Output_Finishing,
                1,
                canStop: false
            );
        });

        static string Left(double ratio, string time) => $"{ratio:P0} · {string.Format(Strings.Output_TimeLeft, time)}";

        void AssertRow(OutputProgress progress, string title, string? status, double? ratio, bool canStop = true)
        {
            output.Progress.Value = progress;
            HeadlessTestHelpers.Settle();
            Assert.That(row.FileTitle.Value, Is.EqualTo(title), $"{progress}");
            Assert.That(row.FileStatus.Value, Is.EqualTo(status), $"{progress}");
            Assert.That(
                row.Status.Value,
                Is.EqualTo($"{AgentStrings.Title} · {status ?? Strings.Encoding}"),
                $"{progress}"
            );
            Assert.That(row.IsIndeterminate.Value, Is.EqualTo(ratio is null), $"{progress}");
            Assert.That(row.Ratio.Value, Is.EqualTo(ratio ?? 0), $"{progress}");
            Assert.That(row.CanStop.Value, Is.EqualTo(canStop), $"{progress}");
        }
    }

    [AvaloniaTest]
    public void An_export_of_a_profile_is_not_put_down_to_an_agent()
    {
        using var row = new RunningOutputViewModel(new TestRunningOutput("Default") { IsByAgent = false });

        Assert.That(row.Status.Value, Is.EqualTo(Strings.Output_Waiting));
    }

    [AvaloniaTest]
    public void An_export_is_stopped_once_and_says_so()
    {
        var output = new TestRunningOutput("teaser.mp4");
        using var row = new RunningOutputViewModel(output);
        output.Progress.Value = new OutputProgress(OutputStage.Running, 0.5);
        HeadlessTestHelpers.Settle();

        row.Stop();
        row.Stop();

        Assert.Multiple(() =>
        {
            Assert.That(output.StopCount, Is.EqualTo(1));
            Assert.That(row.CanStop.Value, Is.False);
            Assert.That(row.FileStatus.Value, Is.EqualTo(Strings.Output_Stopping));
            Assert.That(row.Ratio.Value, Is.EqualTo(0.5));
        });
    }

    [AvaloniaTest]
    public void A_row_stays_the_same_while_others_come_and_go()
    {
        using var rows = new RunningOutputRows();
        var first = new TestRunningOutput("first.mp4");
        var second = new TestRunningOutput("second.mp4");
        var third = new TestRunningOutput("third.mp4");

        rows.Show([first, second]);
        RunningOutputViewModel kept = rows.Items[1];
        rows.Show([second, third]);

        Assert.That(rows.Items.Select(row => row.Output), Is.EqualTo(new[] { second, third }));
        Assert.That(rows.Items[0], Is.SameAs(kept));
    }

    [Test]
    public void Only_some_reports_are_published_and_the_rest_is_estimated_after_the_first_frames()
    {
        var tracker = new OutputProgressTracker();
        var published = new List<OutputProgress>();
        using IDisposable subscription = tracker.Progress.Subscribe(published.Add);

        tracker.Start();
        tracker.Report(0, TimeSpan.FromSeconds(0.5));
        tracker.Report(0.1, TimeSpan.FromSeconds(1));
        tracker.Report(0.11, TimeSpan.FromSeconds(1.05));
        tracker.Report(0.25, TimeSpan.FromSeconds(10));
        tracker.Publish();
        tracker.CompletePublishing();
        tracker.Start();
        tracker.Report(0.5, TimeSpan.FromSeconds(1));

        Assert.That(
            published,
            Is.EqualTo(
                new OutputProgress[]
                {
                    new(OutputStage.Waiting),
                    new(OutputStage.Running),
                    new(OutputStage.Running, 0.1),
                    new(OutputStage.Running, 0.25, TimeSpan.FromSeconds(30)),
                    new(OutputStage.Publishing, 1),
                    new(OutputStage.Published, 1),
                    new(OutputStage.Running),
                    new(OutputStage.Running, 0.5),
                }
            )
        );
    }
}
