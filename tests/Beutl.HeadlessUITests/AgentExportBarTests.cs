using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.OutputTab;
using Beutl.Language;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The bar over the composer that shows the exports which turns of the thread started.
[TestFixture, NonParallelizable]
public sealed class AgentExportBarTests
{
    [AvaloniaTest]
    public async Task The_bar_outlives_the_turn_and_goes_with_its_export()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var view = new AgentTabView { DataContext = viewModel };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 520);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            Assert.That(viewModel.HasExports, Is.False);
            TestRunningOutput export = await SendAndExportAsync(workspace, viewModel, "teaser.mp4");

            Assert.That(viewModel.IsRunning, Is.False);
            Assert.That(Bar(view).IsOpen, Is.True);
            export.Progress.Value = new OutputProgress(OutputStage.Running, 0.43, TimeSpan.FromSeconds(31));
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(
                    Texts(view),
                    Is.EqualTo(
                        new[]
                        {
                            string.Format(AgentStrings.ExportingFile, "teaser.mp4"),
                            $"{0.43:P0} · {string.Format(Strings.Output_TimeLeft, "0:31")}",
                        }
                    )
                );
                Assert.That(Bar(view).GetVisualDescendants().OfType<ProgressBar>().Single().Value, Is.EqualTo(0.43));
            });

            workspace.RunningOutputs.Value = [];
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(Bar(view).IsOpen, Is.False);
                Assert.That(viewModel.Exports, Has.Count.EqualTo(1), "the row stays while the bar closes");
            });
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return Bar(view).Bounds.Height == 0;
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_thread_shows_the_exports_of_its_own_turns_alone()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        TestRunningOutput first = await SendAndExportAsync(workspace, viewModel, "first.mp4");
        AgentThreadMetadata firstThread = viewModel.SelectedThread!;
        await viewModel.NewThreadAsync();
        Assert.That(viewModel.HasExports, Is.False);
        TestRunningOutput second = await SendAndExportAsync(workspace, viewModel, "second.mp4");
        var third = new TestRunningOutput("third.mp4", second.AgentThreadId);
        workspace.RunningOutputs.Value =
        [
            first,
            second,
            // Of an agent outside Beutl, and of an output profile.
            new TestRunningOutput("outside.mp4"),
            new TestRunningOutput("Default") { IsByAgent = false },
            third,
        ];
        HeadlessTestHelpers.Settle();

        Assert.That(viewModel.Exports.Select(export => export.Output), Is.EqualTo(new[] { second, third }));
        await viewModel.SelectThreadAsync(firstThread);
        Assert.That(viewModel.Exports.Select(export => export.Output), Is.EqualTo(new[] { first }));
    }

    // Returns once the turn has ended, which its export outlives.
    private static async Task<TestRunningOutput> SendAndExportAsync(
        AgentTabTestWorkspace workspace,
        AgentTabViewModel viewModel,
        string fileName
    )
    {
        TestRunningOutput? export = null;
        workspace.Bridge.Script = (turn, _) =>
        {
            export = new TestRunningOutput(fileName, turn.ThreadId);
            workspace.RunningOutputs.Value = workspace.RunningOutputs.Value.Add(export);
            workspace.Bridge.Emit(
                new AgentAssistantMessageCompleted(
                    turn.ThreadId,
                    turn.TurnId,
                    DateTimeOffset.UtcNow,
                    $"Exporting {fileName} in the background.",
                    "message"
                )
            );
            return Task.CompletedTask;
        };
        viewModel.Prompt = $"Export this scene as {fileName}";
        await viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel is { IsRunning: false, HasExports: true });
        return export!;
    }

    private static RevealHost Bar(AgentTabView view) =>
        view.GetVisualDescendants().OfType<AgentExportBar>().Single().FindAncestorOfType<RevealHost>()!;

    private static string?[] Texts(AgentTabView view) =>
        [
            .. Bar(view)
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible)
                .Select(text => text.Text),
        ];
}
