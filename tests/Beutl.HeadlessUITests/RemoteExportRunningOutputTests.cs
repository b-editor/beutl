using System.Reactive.Disposables;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.AgentToolkit.Rendering;
using Beutl.Audio;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.SleepPrevention;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class RemoteExportRunningOutputTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [AvaloniaTest]
    public async Task Phone_export_is_visible_until_completion()
    {
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var blocker = new OutputSleepBlocker(TestShell.Editor.RunningOutputs, () =>
        {
            acquired.TrySetResult();
            return Task.FromResult(Disposable.Create(() => released.TrySetResult()));
        }, TimeSpan.Zero);
        await WithExportAsync(async (sources, encoder, project, scene) =>
        {
            var reads = Channel.CreateBounded<int>(1);
            encoder.Reads = reads.Reader;
            var job = await StartAsync(sources, project, scene);
            Assert.That(TestShell.Editor.RunningOutputs.Value, Has.Length.EqualTo(1));
            var output = TestShell.Editor.RunningOutputs.Value.Single();
            Assert.That(output.IsByAgent, Is.False);
            Assert.That(output.AgentThreadId, Is.Null);
            Assert.That(output.Title, Is.EqualTo($"{Path.GetFileName(scene)} - {output.Name}"));
            await encoder.Started.Task.WaitAsync(s_timeout);
            Assert.That(output.Name, Is.EqualTo($"phone-export-{job.Id}.mp4"));
            Assert.That(output.DestinationFile, Is.EqualTo(Path.Combine(BeutlHomeIsolation.CurrentHome!, "remote-control", "exports", output.Name)));
            Assert.That(TestShell.Editor.ActiveWorkspace.Value.FindRunningOutputWriting(output.DestinationFile!), Is.SameAs(output));
            await acquired.Task.WaitAsync(s_timeout);
            var status = TestShell.MainViewModel.Status;
            // The tracker throttles progress. Keep requesting samples until a report reaches the title bar.
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                if (status.OutputProgress.Value > 0) return true;
                reads.Writer.TryWrite(1);
                return false;
            });
            reads.Writer.Complete();
            // The title bar shows the rows when no scene export panel is available.
            TestShell.Editor.SelectedTabItem.Value = null;
            await HeadlessTestHelpers.WaitUntilAsync(() => status.HasRunningOutputs.Value && status.RunningOutputs.Single().Ratio.Value > 0);
            Assert.That(status.RunningOutputs.Single().Title, Is.EqualTo(output.Title));
            Assert.That(status.RunningOutputs.Single().Status.Value, Does.Not.StartWith(AgentStrings.Title));
            encoder.Release.SetResult();
            await CheckEndAsync(job.End, RemoteExportState.Completed);
            await released.Task.WaitAsync(s_timeout);
        });
    }

    [AvaloniaTest]
    public Task Exit_can_be_declined_then_confirmed()
        => WithExportAsync(async (sources, encoder, project, scene) =>
        {
            var job = await StartAsync(sources, project, scene);
            await encoder.Started.Task.WaitAsync(s_timeout);
            var output = TestShell.Editor.RunningOutputs.Value.Single();
            int questions = 0;
            var prompt = new RunningOutputsExitPrompt(TestShell.Editor)
            {
                ConfirmAsync = (dialog, _) =>
                {
                    var panel = (StackPanel)dialog.Content!;
                    Assert.That(panel.Children.OfType<TextBlock>().Select(block => block.Text), Does.Contain(output.Title));
                    return Task.FromResult(++questions == 1 ? FAContentDialogResult.None : FAContentDialogResult.Primary);
                }
            };
            Assert.That(await prompt.TryStopOutputsAsync(), Is.False);
            Assert.That(TestShell.Editor.RunningOutputs.Value.Single(), Is.SameAs(output));
            Assert.That(job.End.IsCompleted, Is.False);
            Assert.That(await prompt.TryStopOutputsAsync(), Is.True);
            Assert.That(questions, Is.EqualTo(2));
            await CheckEndAsync(job.End, RemoteExportState.Cancelled);
        });

    [AvaloniaTest]
    [TestCase("desktop")]
    [TestCase("phone")]
    [TestCase("all")]
    [TestCase("failure")]
    public Task Ending_an_export_releases_the_workspace(string action)
        => WithExportAsync(async (sources, encoder, project, scene) =>
        {
            var activity = TestShell.Editor.ActiveWorkspace.Value.Activity;
            var job = await StartAsync(sources, project, scene);
            await encoder.Started.Task.WaitAsync(s_timeout);
            var output = TestShell.Editor.RunningOutputs.Value.Single();
            Assert.That(activity.CountOf(SessionActivityKind.Output), Is.EqualTo(1));
            switch (action)
            {
                case "desktop":
                    output.Stop();
                    output.Stop();
                    break;
                case "phone":
                    sources.CancelExport(job.Id, "account");
                    break;
                case "all":
                    sources.CancelRunningExports();
                    break;
                case "failure":
                    encoder.Release.SetException(new IOException("Encoding failed"));
                    break;
            }
            await CheckEndAsync(job.End, action == "failure" ? RemoteExportState.Failed : RemoteExportState.Cancelled);
            await HeadlessTestHelpers.WaitUntilAsync(() => activity.CountOf(SessionActivityKind.Output) == 0);
            output.Stop();
        });

    [AvaloniaTest]
    public Task Two_exports_finish_independently_and_a_third_is_rejected()
        => WithExportAsync(async (sources, encoder, project, scene) =>
        {
            var first = await StartAsync(sources, project, scene);
            await encoder.Started.Task.WaitAsync(s_timeout);
            var second = await StartAsync(sources, project, scene);
            Assert.That(TestShell.Editor.RunningOutputs.Value.Length, Is.EqualTo(2));
            try
            {
                await StartAsync(sources, project, scene);
                Assert.Fail("Accepted a third export");
            }
            catch (RemoteRpcException ex)
            {
                Assert.That(ex.Code, Is.EqualTo(RemoteErrorCodes.InvalidParams));
            }
            Assert.That(TestShell.Editor.RunningOutputs.Value.Length, Is.EqualTo(2));
            encoder.Release.SetResult();
            await CheckEndAsync(first.End, RemoteExportState.Completed, 1);
            Assert.That(TestShell.Editor.RunningOutputs.Value.Single().Name, Does.Contain(second.Id));
            encoder.SecondRelease.SetResult();
            await CheckEndAsync(second.End, RemoteExportState.Completed);
        });

    [AvaloniaTest]
    public Task A_background_project_owns_the_export_even_for_a_submillisecond_duration()
        => WithExportAsync(async (sources, encoder, project, scene) =>
        {
            var workspace = TestShell.Editor.ActiveWorkspace.Value;
            await TestShell.OpenNewSceneAsync("foreground", reset: false);
            Assert.That(TestShell.Editor.ActiveWorkspace.Value, Is.Not.SameAs(workspace));
            var job = await StartAsync(sources, project, scene);
            await encoder.Started.Task.WaitAsync(s_timeout);
            Assert.That(sources.GetExport(job.Id, "account")!.TotalFrames, Is.Zero);
            Assert.That(workspace.Activity.CountOf(SessionActivityKind.Output), Is.EqualTo(1));
            Assert.That(TestShell.Editor.ActiveWorkspace.Value.Activity.CountOf(SessionActivityKind.Output), Is.Zero);
            Assert.That(TestShell.Editor.RunningOutputs.Value.Single().Name, Does.Contain(job.Id));
            encoder.Release.SetResult();
            await CheckEndAsync(job.End, RemoteExportState.Completed);
        }, 0.0005);

    [AvaloniaTest]
    public Task A_throwing_initial_callback_rolls_back_registration()
        => WithExportAsync(async (sources, encoder, project, scene) =>
        {
            string id = Guid.NewGuid().ToString("N");
            var outputs = TestShell.Editor.RunningOutputs;
            IRunningOutput? stale = null;
            try
            {
                await sources.StartExportAsync(id, "project", project, scene, "account",
                    _ =>
                    {
                        stale = outputs.Value.Single();
                        throw new IOException("Disconnected");
                    }, CancellationToken.None);
                Assert.Fail("Expected the callback to throw");
            }
            catch (IOException)
            {
                Assert.That(sources.GetExport(id, "account"), Is.Null);
                stale!.Stop();
                Assert.That(TestShell.Editor.RunningOutputs.Value, Is.Empty);
                Assert.That(TestShell.Editor.ActiveWorkspace.Value.Activity.CountOf(SessionActivityKind.Output), Is.Zero);
            }
        });

    private static async Task<(string Id, Task<RemoteExport> End)> StartAsync(AppRemoteProjectSources sources, string project, string scene)
    {
        string id = Guid.NewGuid().ToString("N");
        var ended = new TaskCompletionSource<RemoteExport>(TaskCreationOptions.RunContinuationsAsynchronously);
        await sources.StartExportAsync(id, "project", project, scene, "account", export =>
        {
            if (export.State != RemoteExportState.Running) ended.TrySetResult(export);
        }, CancellationToken.None);
        return (id, ended.Task);
    }

    private static async Task CheckEndAsync(Task<RemoteExport> end, RemoteExportState expected, int remaining = 0)
    {
        var export = await end.WaitAsync(s_timeout);
        Assert.That(export.State, Is.EqualTo(expected), export.Message);
        await HeadlessTestHelpers.WaitUntilAsync(() => TestShell.Editor.RunningOutputs.Value.Length == remaining);
    }

    private static async Task WithExportAsync(Func<AppRemoteProjectSources, PhoneEncoder, string, string, Task> check, double seconds = 1)
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("phone-export", duration: MediaTime.FromSeconds(seconds));
        var encoder = new PhoneEncoder();
        await using var agents = new AgentRuntimeManager(new AgentTabTestBridge(),
            new AgentThreadStore(CreateDirectory("phone-export-")), new AgentBinaryLocator(probeVersions: false));
        await using var api = RemoteTestPhone.CreateApi();
        using var sources = new AppRemoteProjectSources(BeutlApplication.Current, TestShell.Configuration.ViewConfig, agents,
            TestShell.Project.Sessions.Ledger, TestShell.CreateRenderServices(), TestShell.Configuration.EditorConfig, api,
            TestShell.Configuration, ((TestApp)Application.Current!).Services)
        {
            Encoders = new EncoderRegistration(encoder)
        };
        try
        {
            await check(sources, encoder, project.Uri!.LocalPath, scene.Uri!.LocalPath);
        }
        finally
        {
            sources.CancelRunningExports();
            await HeadlessTestHelpers.WaitUntilAsync(() => TestShell.Editor.RunningOutputs.Value.IsEmpty);
        }
    }

    private sealed class PhoneEncoder : ControllableEncodingExtension
    {
        public TaskCompletionSource SecondRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;
        public ChannelReader<int>? Reads { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override IEnumerable<string> SupportExtensions() => [".mp4"];

        public override EncodingController CreateController(string file) => new Controller(file, this);

        private sealed class Controller(string file, PhoneEncoder owner) : EncodingController(file)
        {
            public override bool IsVideoEnabled => false;

            public override VideoEncoderSettings VideoSettings { get; } = new();

            public override AudioEncoderSettings AudioSettings { get; } = new();

            public override async ValueTask Encode(IFrameProvider frames, ISampleProvider samples, CancellationToken token)
            {
                using AudioBuffer? firstHalf = await samples.ReadNextSamples((int)(samples.SampleCount / 2));
                var release = Interlocked.Increment(ref owner._started) == 1 ? owner.Release : owner.SecondRelease;
                owner.Started.TrySetResult();
                if (owner.Reads is { } reads)
                {
                    await foreach (int count in reads.ReadAllAsync(token))
                    {
                        using AudioBuffer? next = await samples.ReadNextSamples(count);
                    }
                }
                await release.Task.WaitAsync(token);
                await File.WriteAllTextAsync(OutputFile, "encoded", token);
            }
        }
    }
}
