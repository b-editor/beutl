using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media.Encoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// An export an agent runs over live MCP, as the editor lists, stops and reports it.
[TestFixture, NonParallelizable]
public sealed class AgentExportTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
    private HeldEncoder _encoder = null!;
    private NotificationCapture _notifications = null!;
    private EditViewModel _editor = null!;
    private AgentHostEndpoint _host = null!;
    private McpClient _client = null!;
    private Scene _scene = null!;
    private string _jobId = null!;

    private string Title => Path.GetFileName(_scene.Uri!.LocalPath) + " - movie.held";

    [AvaloniaTest]
    public async Task An_export_is_listed_while_it_runs_and_reported_when_it_is_done()
    {
        await StartExportAsync();
        try
        {
            TitleBarStatusViewModel status = TestShell.MainViewModel.Status;
            HeadlessTestHelpers.Settle();
            RunningOutputViewModel row = status.RunningOutputs.Single();
            Assert.Multiple(() =>
            {
                Assert.That(row.Title, Is.EqualTo(Title));
                Assert.That(row.Status.Value, Is.EqualTo($"{AgentStrings.Title} · {0.5:P0}"));
                Assert.That(row.Output.AgentThreadId, Is.Null);
                Assert.That(status.OutputProgress.Value, Is.EqualTo(0.5));
                Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.Output));
            });

            _encoder.Release.SetResult();
            await WaitForNoOutputAsync();

            Notification notification = _notifications.Single();
            Assert.Multiple(() =>
            {
                Assert.That(notification.Type, Is.EqualTo(NotificationType.Success));
                Assert.That(notification.Message, Does.Contain("movie.held"));
                Assert.That(notification.Actions!.Single().Text, Is.EqualTo(Strings.OpenFolder));
            });
        }
        finally
        {
            await EndAsync();
        }
    }

    [AvaloniaTest]
    public async Task Exiting_asks_about_the_export_and_the_agent_learns_who_stopped_it()
    {
        await StartExportAsync();
        try
        {
            string? asked = null;
            var prompt = new RunningOutputsExitPrompt(TestShell.Editor)
            {
                ConfirmAsync = (dialog, _) =>
                {
                    asked = ((StackPanel)dialog.Content!).Children.OfType<TextBlock>().Last().Text;
                    return Task.FromResult(FAContentDialogResult.Primary);
                },
            };

            Assert.That(await prompt.TryStopOutputsAsync(), Is.True);

            JsonObject job = await ReadJobAsync();
            Assert.Multiple(() =>
            {
                Assert.That(asked, Is.EqualTo(Title));
                Assert.That(TestShell.Editor.RunningOutputs.Value, Is.Empty);
                Assert.That(job["state"]!.GetValue<string>(), Is.EqualTo("cancelled"));
                Assert.That(job["error"]!["code"]!.GetValue<string>(), Is.EqualTo(ErrorCode.StoppedByUser));
            });
            HeadlessTestHelpers.Settle();
            Assert.That(_notifications.All, Is.Empty);
        }
        finally
        {
            await EndAsync();
        }
    }

    [AvaloniaTest]
    public async Task An_export_outlives_the_turn_that_started_it_in_its_thread_and_can_be_stopped_there()
    {
        await StartHostAsync();
        string home = TestShell.NewWorkspace($"agent-export-home-{Guid.NewGuid():N}");
        var bridge = new AgentTabTestBridge
        {
            Script = async (turn, _) =>
            {
                _client = await ConnectAsync(_host, turn.ThreadId);
                await CallExportAsync();
            },
        };
        var config = new AiAgentConfig
        {
            StdioCommand = { Value = "test-mcp" },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
            DefaultRuntimeProviderId = { Value = "codex" },
        };
        await using var runtime = new AgentRuntimeManager(
            bridge,
            new AgentThreadStore(home),
            new AgentBinaryLocator(probeVersions: false)
        );
        var workspace = new BeutlAgentWorkspaceHost(runtime, _host, config, home);
        using AgentTabViewModel tab = workspace.CreateWorkspace(_editor)!;
        try
        {
            await tab.InitializeAsync();
            tab.Prompt = "Export this scene";
            await tab.SendAsync();
            await _encoder.Started.Task.WaitAsync(s_timeout);
            await HeadlessTestHelpers.WaitUntilAsync(() => tab is { IsRunning: false, HasExports: true });

            RunningOutputViewModel export = tab.Exports.Single();
            Assert.Multiple(() =>
            {
                Assert.That(
                    export.FileTitle.Value,
                    Is.EqualTo(string.Format(AgentStrings.ExportingFile, "movie.held"))
                );
                Assert.That(export.FileStatus.Value, Is.EqualTo($"{0.5:P0}"));
            });

            export.Stop();
            await WaitForNoOutputAsync();

            JsonObject job = await ReadJobAsync();
            Assert.Multiple(() =>
            {
                Assert.That(tab.HasExports, Is.False);
                Assert.That(job["error"]!["code"]!.GetValue<string>(), Is.EqualTo(ErrorCode.StoppedByUser));
            });
        }
        finally
        {
            await EndAsync();
            await workspace.ThreadSessions.DisposeAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_failed_export_is_reported_with_its_file()
    {
        await StartExportAsync();
        try
        {
            _encoder.Release.SetException(new IOException("disk full"));
            await WaitForNoOutputAsync();

            Notification notification = _notifications.Single();
            Assert.Multiple(() =>
            {
                Assert.That(notification.Type, Is.EqualTo(NotificationType.Error));
                Assert.That(notification.Title, Is.EqualTo(MessageStrings.OutputException));
                Assert.That(notification.Message, Is.EqualTo("movie.held: disk full"));
            });
        }
        finally
        {
            await EndAsync();
        }
    }

    // An export runs on threads that have the language of the system.
    [AvaloniaTest]
    public async Task Its_notices_are_in_the_language_of_the_app()
    {
        (_, Scene scene, _) = await TestShell.OpenNewSceneAsync("agent-export");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            using var export = new AgentExport(
                TestShell.Editor.ActiveWorkspace.Value,
                scene,
                "movie.held",
                TestShell.Notifications
            );
            await Task.Run(() =>
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es");
                export.Complete();
                export.Fail(new IOException("disk full"));
            });
            HeadlessTestHelpers.Settle();

            Assert.That(
                notifications.All.Select(notification => notification.Title),
                Is.EqualTo(new[] { Strings.Completed, MessageStrings.OutputException })
            );
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // Returns while the encoder holds the export half way.
    private async Task StartExportAsync()
    {
        await StartHostAsync();
        _client = await ConnectAsync(_host);
        await CallExportAsync();
        await _encoder.Started.Task.WaitAsync(s_timeout);
    }

    private async Task StartHostAsync()
    {
        (_, _scene, _editor) = await TestShell.OpenNewSceneAsync("agent-export", duration: MediaTime.FromSeconds(1));
        _encoder = new HeldEncoder();
        _notifications = new NotificationCapture(TestShell.Notifications);
        _host = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, new AiAgentConfig())
        {
            Encoders = new EncoderRegistration(_encoder),
        };
        await _host.StartAsync();
    }

    private async Task CallExportAsync()
    {
        JsonObject export = Success(
            await _client.CallToolAsync(
                "export_video",
                new Dictionary<string, object?>
                {
                    ["sceneId"] = _scene.Id.Value.ToString(),
                    ["outputPath"] = Path.Combine(Path.GetDirectoryName(_scene.Uri!.LocalPath)!, "movie.held"),
                    ["background"] = true,
                }
            )
        );
        _jobId = export["jobId"]!.GetValue<string>();
    }

    private async Task<JsonObject> ReadJobAsync() =>
        Success(await _client.CallToolAsync("read_render_job", new Dictionary<string, object?> { ["jobId"] = _jobId }));

    private async Task EndAsync()
    {
        _encoder.Release.TrySetResult();
        await WaitForNoOutputAsync();
        await _client.DisposeAsync();
        await _host.DisposeAsync();
        _notifications.Dispose();
        await TestReset.ResetShellAsync();
    }

    // A notice is posted before the output ends, so it has been shown as well.
    private static async Task WaitForNoOutputAsync()
    {
        await HeadlessTestHelpers.WaitUntilAsync(() => TestShell.Editor.RunningOutputs.Value.IsEmpty, s_timeout);
        HeadlessTestHelpers.Settle();
    }
}
