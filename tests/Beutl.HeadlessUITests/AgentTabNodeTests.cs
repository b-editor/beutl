using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.RuntimeComponents;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The download of Node.js, which the first use of an agent starts: what stands above the composer meanwhile, and what becomes
// of a message that is sent before it has ended.
public sealed class AgentTabNodeTests
{
    private const string Message = "タイトルをフェードインさせて";

    [AvaloniaTest]
    public async Task AMessageSentDuringTheDownloadGoesOutWhenItEnds()
    {
        using var ui = new AgentTabPhase5Tests.JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace();
        await workspace
            .ThreadSessions.ForProject(workspace.ProjectPath)
            .SaveDraftByKeyAsync(AgentDraftStore.DefaultDraftKey, new AgentDraft("タイトル", []));
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Open(model);
        CultureInfo culture = await SetCultureOfPostedJobsAsync(CultureInfo.CurrentUICulture);
        try
        {
            Assert.That(
                (model.Prompt, model.HasNodeNotice, workspace.Bridge.NodeRequests),
                Is.EqualTo(("タイトル", false, 0)),
                "Nothing is downloaded for a tab that is only open, even with a draft in it."
            );

            model.Prompt = "タイトルを";
            await HeadlessTestHelpers.WaitUntilAsync(() => workspace.Bridge.NodeRequests == 1);
            workspace.Bridge.ReportNode(Downloading());
            await HeadlessTestHelpers.WaitUntilAsync(() => model.HasNodeNotice);
            Assert.That(Visible<ProgressBar>(view, "DownloadProgress")!.IsIndeterminate, Is.True);
            model.Prompt = Message;
            workspace.Bridge.ReportNode(Downloading(18_200_000, 42_600_000));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.NodeNotice!.Progress > 0);
            Capture(window, "node-writing");

            var download = new TaskCompletionSource();
            workspace.Bridge.NodeDownload = download.Task;
            var sending = model.SendAsync();
            workspace.Bridge.ReportNode(Downloading(35_100_000, 42_600_000));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.IsRunning && model.NodeNotice!.Progress > 0.8);
            Capture(window, "node-sent");
            Assert.Multiple(() =>
            {
                Assert.That(Visible<TextBlock>(view, "ProgressTitle")!.Text, Is.EqualTo(model.NodeNotice!.Title));
                Assert.That(Visible<TextBlock>(view, "ProgressDetail")!.Text, Is.EqualTo("33.5 / 40.6 MB"));
                Assert.That(
                    Visible<ProgressBar>(view, "DownloadProgress")!.Value,
                    Is.EqualTo(35.1 / 42.6).Within(0.001)
                );
                Assert.That(workspace.Submissions, Is.Empty);
                Assert.That(
                    workspace.Bridge.NodeRequests,
                    Is.EqualTo(2),
                    "Once as the user began to write, and once for the message."
                );
            });

            workspace.Bridge.ReportNode(RuntimeComponentStatus.Idle);
            download.SetResult();
            await sending;
            await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning && !model.HasNodeNotice);
            Assert.That(workspace.Submissions.Select(item => item.Prompt), Is.EqualTo(new[] { Message }));
            Capture(window, "node-done");
        }
        finally
        {
            await SetCultureOfPostedJobsAsync(culture);
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task AFailedDownloadKeepsTheMessageAndOneClickSendsIt()
    {
        using var ui = new AgentTabPhase5Tests.JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Open(model);
        CultureInfo culture = await SetCultureOfPostedJobsAsync(CultureInfo.CurrentUICulture);
        try
        {
            FailNode(workspace, isOffline: true);
            model.Prompt = Message;
            await model.SendAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning && model.HasNodeNotice);
            Capture(window, "node-failed");
            Assert.Multiple(() =>
            {
                Assert.That(Visible<TextBlock>(view, "FailureTitle")!.Text, Is.EqualTo(model.NodeNotice!.Title));
                Assert.That(Visible<SelectableTextBlock>(view, "FailureDetail")!.Text, Does.Contain("nuget.org"));
                Assert.That(model.QueuedMessages.Select(item => item.Text), Is.EqualTo(new[] { Message }));
                Assert.That(model.Diagnostic, Is.Null, "The failure is told once.");
                Assert.That(workspace.Submissions, Is.Empty);
            });

            workspace.Bridge.NodeDownload = Task.CompletedTask;
            Click(Visible<Button>(view, "Retry")!);
            await HeadlessTestHelpers.WaitUntilAsync(() => workspace.Submissions.Count == 1 && !model.IsRunning);
            Assert.That(workspace.Submissions[0].Prompt, Is.EqualTo(Message));
            Assert.That(model.QueuedMessages, Is.Empty);
        }
        finally
        {
            await SetCultureOfPostedJobsAsync(culture);
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task AFailureThatKeptNoMessageBackIsClosedOrTriedAgain()
    {
        using var ui = new AgentTabPhase5Tests.JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Open(model);
        try
        {
            FailNode(workspace, isOffline: false);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.HasNodeNotice);
            HeadlessTestHelpers.Render(8);
            Assert.That(
                Visible<SelectableTextBlock>(view, "FailureDetail")!.Text,
                Is.EqualTo("The server stopped sending.")
            );

            Click(Visible<Button>(view, "Retry")!);
            await HeadlessTestHelpers.WaitUntilAsync(() => workspace.Bridge.NodeRequests == 1);
            Assert.That(workspace.Submissions, Is.Empty);

            Click(Visible<Button>(view, "CloseNotice")!);
            Assert.That(model.HasNodeNotice, Is.False);

            FailNode(workspace, isOffline: false);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.HasNodeNotice);
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task AThreadThatALimitStoppedDownloadsNothingUntilTheUserWrites()
    {
        await using var workspace = new AgentTabTestWorkspace();
        workspace.Bridge.HasNode = false;
        workspace.Bridge.PlanLimits = [new(100, 300, DateTimeOffset.UtcNow.AddHours(2), IsReached: true)];
        var thread = await workspace.Runtime.CreateThreadAsync(
            workspace.ProjectPath,
            workspace.ProviderDescriptors[0],
            "Stopped",
            AgentPermissionMode.Auto
        );
        var store = new AgentThreadStore(workspace.Root);
        Guid turn = Guid.NewGuid();
        await store.AppendAsync(
            workspace.ProjectPath,
            new AgentUserMessage(thread.Id, turn, DateTimeOffset.UtcNow, Message)
        );
        await store.AppendAsync(
            workspace.ProjectPath,
            new AgentTurnFailed(
                thread.Id,
                turn,
                DateTimeOffset.UtcNow,
                "You've hit your limit.",
                AgentDiagnosticKind.RateLimited
            )
        );
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        HeadlessTestHelpers.Settle();
        Assert.That((model.SelectedThread?.Title, model.UsageNotice?.IsReached), Is.EqualTo(("Stopped", (bool?)false)));
        Assert.That((workspace.Bridge.NodeRequests, workspace.Bridge.PlanRequests), Is.EqualTo((0, 0)));

        model.Prompt = Message;
        await HeadlessTestHelpers.WaitUntilAsync(() => workspace.Bridge.NodeRequests == 1);
        Assert.That(workspace.Bridge.PlanRequests, Is.Zero);

        workspace.Bridge.HasNode = true;
        workspace.Bridge.ReportNode(RuntimeComponentStatus.Idle);
        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice?.IsReached == true);
        Assert.That(workspace.Bridge.PlanRequests, Is.EqualTo(1));
    }

    private static void FailNode(AgentTabTestWorkspace workspace, bool isOffline)
    {
        RuntimeComponentFailureKind kind = isOffline
            ? RuntimeComponentFailureKind.Offline
            : RuntimeComponentFailureKind.Other;
        var failure = new RuntimeComponentFailure(kind, "The server stopped sending.") { Host = "api.nuget.org" };
        workspace.Bridge.NodeDownload = Task.FromException(new AgentNodeException(failure.Message));
        workspace.Bridge.ReportNode(new(RuntimeComponentState.Failed, Failure: failure));
    }

    private static RuntimeComponentStatus Downloading(long done = 0, long? total = null) =>
        new(RuntimeComponentState.Installing, new(RuntimeComponentInstallStage.Downloading, done, total));

    // The notice is made in a job that is posted to the UI thread, which runs it with the culture of the thread and not with
    // that of the test.
    private static Task<CultureInfo> SetCultureOfPostedJobsAsync(CultureInfo culture) =>
        Task.Run(() =>
            Dispatcher
                .UIThread.InvokeAsync(() =>
                {
                    CultureInfo old = CultureInfo.CurrentUICulture;
                    CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = culture;
                    return old;
                })
                .GetTask()
        );

    private static T? Visible<T>(Control root, string name)
        where T : Control =>
        root.GetVisualDescendants()
            .OfType<T>()
            .SingleOrDefault(control => control.Name == name && control.IsEffectivelyVisible);

    private static (AgentTabView View, Window Window) Open(AgentTabViewModel model)
    {
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 610);
        window.Show();
        HeadlessTestHelpers.Render(5);
        return (view, window);
    }

    private static void Close(Window window)
    {
        window.Close();
        HeadlessTestHelpers.Settle();
    }

    private static void Click(Control control)
    {
        FrameClock.SkipMotion(TopLevel.GetTopLevel(control)!);
        HeadlessTestHelpers.Click(control, move: true, ticks: 4);
    }

    private static void Capture(Window window, string name)
    {
        FrameClock.SkipMotion(window);
        HeadlessTestHelpers.Render(6);
        HeadlessCapture.SaveIfRequested(window, string.Empty, name);
    }
}
