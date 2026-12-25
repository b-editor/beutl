using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Controls.Styling.Themes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Core.RuntimeComponents;
using Beutl.ViewModels;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

/// <summary>
/// What the editor says and does about the software it installs while it runs: the title bar's status, the notifications, and the frames
/// that were drawn without it.
/// </summary>
[TestFixture]
public sealed class RuntimeInstallationTests
{
    private const long Megabyte = 1024 * 1024;

    private string _home = null!;
    private RuntimeComponentManager _components = null!;

    [SetUp]
    public void SetUp()
    {
        _home = Directory.CreateTempSubdirectory("beutl-installation-").FullName;
        _components = new RuntimeComponentManager(_home, () => new FakeServer(_ => throw new AssertionException("Nothing is to be downloaded.")));
    }

    [TearDown]
    public void TearDown()
    {
        _components.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [AvaloniaTest]
    public async Task The_status_shows_what_is_installed_and_then_why_it_failed()
    {
        var installation = new Installation();
        RuntimeComponentInstaller installer = _components.Register(installation.Of(_home, "FFmpeg"));
        (EditorService editorService, AgentHostEndpoint endpoint) = CreateServices();
        await using (endpoint)
        {
            using var status = new TitleBarStatusViewModel(
                Observable.Return(false), editorService, endpoint, Observable.Return<AuthenticatedUser?>(null), components: _components);
            Dispatcher.UIThread.RunJobs();
            Assert.That((status.Activities.Value, status.HasInstallations.Value, status.ToolTip.Value),
                Is.EqualTo((TitleBarActivities.None, false, StatusStrings.Title)));

            installer.Start();
            await installation.ReportAsync(75 * Megabyte, 300 * Megabyte);
            await HeadlessTestHelpers.WaitUntilAsync(() => status.InstallProgress.Value == 0.25);
            RuntimeInstallationViewModel row = status.Installations.Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.Install));
                Assert.That(status.InstallationsText.Value, Is.EqualTo(string.Format(StatusStrings.RunningCount, 1)));
                Assert.That(row.Text.Value, Is.EqualTo(string.Format(ComponentStrings.Downloading, "75 / 300 MB")));
                Assert.That((row.Name, row.Ratio.Value, row.CanCancel.Value), Is.EqualTo(("FFmpeg", 0.25, true)));
                Assert.That(status.ToolTip.Value, Does.Contain($"FFmpeg: {row.Text.Value}"));
            }

            installation.Fail(new RuntimeComponentException("503") { Kind = RuntimeComponentFailureKind.ServerError, Host = "example.com", StatusCode = System.Net.HttpStatusCode.ServiceUnavailable });
            await HeadlessTestHelpers.WaitUntilAsync(() => row.IsFailed.Value);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.None), "Nothing runs, so nothing moves.");
                Assert.That(status.InstallProgress.Value, Is.Null);
                Assert.That(status.Installations.Single(), Is.SameAs(row));
                Assert.That(row.Text.Value, Is.EqualTo(string.Format(ComponentStrings.FailureServer, "example.com", 503)));
                Assert.That(status.InstallationsText.Value, Is.EqualTo(ComponentStrings.Failed));
            }

            installation.Finish();
            row.Retry();
            await HeadlessTestHelpers.WaitUntilAsync(() => !status.HasInstallations.Value);
            Assert.That(status.Installations, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task The_popup_has_a_row_for_each_installation_with_a_button_that_stops_it()
    {
        ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
        var downloading = new Installation();
        var failing = new Installation();
        RuntimeComponentInstaller first = _components.Register(downloading.Of(_home, "FFmpeg"));
        RuntimeComponentInstaller second = _components.Register(failing.Of(_home, "Node.js"));
        first.Start();
        await downloading.ReportAsync(48 * Megabyte, 87 * Megabyte);
        second.Start();
        failing.Fail(new RuntimeComponentException("No luck.") { Kind = RuntimeComponentFailureKind.Offline, Host = "api.nuget.org" });
        (EditorService editorService, AgentHostEndpoint endpoint) = CreateServices();
        await using (endpoint)
        {
            using var status = new TitleBarStatusViewModel(
                Observable.Return(false), editorService, endpoint, Observable.Return<AuthenticatedUser?>(null), components: _components);
            await HeadlessTestHelpers.WaitUntilAsync(() => status.Installations is [_, { IsFailed.Value: true }]);
            var view = new TitleBarStatusView { DataContext = status, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            var window = new Window { Width = 420, Height = 740, Content = view };
            using var host = new ControlHost(window);
            var button = view.FindControl<Button>("StatusButton")!;
            var flyout = (Flyout)button.Flyout!;
            flyout.ShowAt(button);
            HeadlessTestHelpers.Render(3);
            Control presenter = flyout.Popup.Child!;
            presenter.GetVisualDescendants().OfType<ScrollViewer>().First(viewer => viewer.MaxHeight == 640).ScrollToEnd();
            HeadlessTestHelpers.Render(3);

            ProgressBar[] bars = [.. presenter.GetVisualDescendants().OfType<ProgressBar>().Where(bar => bar.IsEffectivelyVisible)];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bars, Has.Length.EqualTo(1), "A failed installation has no progress to show.");
                Assert.That(bars[0].Value, Is.EqualTo(48d / 87).Within(1e-9));
                Assert.That(VisibleText(presenter), Is.SupersetOf(new[]
                {
                    "FFmpeg", "Node.js", ComponentStrings.Status_Label, string.Format(ComponentStrings.FailureOffline, "api.nuget.org"),
                }));
            }

            HeadlessCapture.SaveIfRequested(presenter, "RuntimeInstallation", "status");

            Button cancel = presenter.GetVisualDescendants().OfType<Button>()
                .Single(item => item.IsEffectivelyVisible && ToolTip.GetTip(item) as string == Strings.Cancel);
            HeadlessTestHelpers.Click(cancel);
            await HeadlessTestHelpers.WaitUntilAsync(() => status.Installations.Count == 1);
            Assert.That(first.Start().Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Declined));
            Button retry = presenter.GetVisualDescendants().OfType<HyperlinkButton>()
                .Single(item => item.IsEffectivelyVisible && item.Content as string == ComponentStrings.Retry);
            failing.Finish();
            HeadlessTestHelpers.Click(retry);
            await HeadlessTestHelpers.WaitUntilAsync(() => status.Installations.Count == 0);
            HeadlessTestHelpers.Render(3);
            Assert.That(VisibleText(presenter), Has.None.EqualTo(ComponentStrings.Status_Label), "Without an installation the rows are not there.");
            flyout.Hide();
        }
    }

    // The same reason is told once, however often something that needs the software tries again.
    [AvaloniaTest]
    public async Task A_failure_is_told_once_until_an_installation_works_or_the_user_tries_again()
    {
        var installation = new Installation();
        installation.Fail(new RuntimeComponentException("No luck."));
        RuntimeComponentInstaller installer = _components.Register(installation.Of(_home, "FFmpeg"));
        installer.RetryDelay = TimeSpan.Zero;
        using var notifications = new NotificationCapture();
        using var notifier = new RuntimeComponentNotifier(_components, notifications);

        await installer.EnsureInstalledAsync(CancellationToken.None);
        Notification first = notifications.Single();
        await installer.EnsureInstalledAsync(CancellationToken.None);
        int afterSame = notifications.All.Count;
        installation.Fail(new RuntimeComponentException("Another one."));
        await installer.EnsureInstalledAsync(CancellationToken.None);
        int afterOther = notifications.All.Count;
        await installer.InstallAsync(reinstall: false, CancellationToken.None);
        int afterUser = notifications.All.Count;

        using (Assert.EnterMultipleScope())
        {
            Assert.That((first.Type, first.Title), Is.EqualTo((NotificationType.Error, "FFmpeg")));
            Assert.That(first.Message, Is.EqualTo(string.Format(ComponentStrings.InstallFailed, "No luck.")));
            Assert.That((afterSame, afterOther, afterUser), Is.EqualTo((1, 2, 3)));
        }

        installation.Finish();
        first.Actions!.Single().Callback();
        await HeadlessTestHelpers.WaitUntilAsync(() => installer.Start().IsInstalled);
    }

    // The preview drew its frames without the software, as something that needs it goes on without it for now.
    [AvaloniaTest]
    public async Task An_open_editor_draws_its_frames_again_once_the_software_is_installed()
    {
        var component = new FakeComponent(Path.Combine(_home, "browser")) { Affects = RuntimeComponentRefresh.Frames };
        await TestReset.ResetShellAsync();
        RuntimeComponentInstaller installer = TestShell.Components.Register(component);
        try
        {
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("installation-frames");
            await AssertDrawsAgainAsync(editor, () => installer.Start());
        }
        finally
        {
            TestShell.Components.Unregister(component);
        }
    }

    private static async Task AssertDrawsAgainAsync(EditViewModel editor, Action change)
    {
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        bool enabled = cache.IsEnabled;
        cache.IsEnabled = true;
        try
        {
            using (Ref<Bitmap> bitmap = Ref<Bitmap>.Create(new Bitmap(16, 16)))
                cache.Add(7, bitmap);
            Assert.That(Exists(), Is.True);

            change();

            await HeadlessTestHelpers.WaitUntilAsync(() => !Exists(), TimeSpan.FromSeconds(5), "The frames drawn without it are kept.");
        }
        finally
        {
            cache.Clear();
            cache.IsEnabled = enabled;
        }

        bool Exists()
        {
            if (!cache.TryGet(7, out Ref<Bitmap>? cached))
                return false;
            cached.Dispose();
            return true;
        }
    }

    private static string[] VisibleText(Control root)
        => [.. root.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text ?? "")];

    // An installation that goes on and ends as the test has it.
    private sealed class Installation
    {
        private readonly TaskCompletionSource<RuntimeComponentInstallContext> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeComponent Of(string home, string name)
            => new(Path.Combine(home, name), name)
            {
                Name = name,
                Installing = (context, token) =>
                {
                    _started.TrySetResult(context);
                    return _end.Task.WaitAsync(token);
                },
            };

        public async Task ReportAsync(long done, long total)
            => (await _started.Task.WaitAsync(TimeSpan.FromSeconds(10)))
                .Report(new RuntimeComponentProgress(RuntimeComponentInstallStage.Downloading, done, total));

        public void Fail(Exception exception)
        {
            if (!_end.TrySetException(exception))
                _end = CreateFailed(exception);
        }

        // The next one ends at once.
        public void Finish() => _end = CreateFinished();

        private static TaskCompletionSource CreateFailed(Exception exception)
        {
            var source = new TaskCompletionSource();
            source.SetException(exception);
            return source;
        }

        private static TaskCompletionSource CreateFinished()
        {
            var source = new TaskCompletionSource();
            source.SetResult();
            return source;
        }
    }

    private static (EditorService EditorService, AgentHostEndpoint Endpoint) CreateServices()
    {
        var editorService = new EditorService(
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            (_, _) => { },
            TestShell.CreateEditorServices().Add<Beutl.Configuration.GlobalConfiguration>(() => TestShell.Configuration), TestShell.Sessions);
        var endpoint = new AgentHostEndpoint(
            new ProjectService(new Beutl.Configuration.ViewConfig(), TestShell.FontManager, TestShell.Notifications, TestShell.Sessions),
            editorService,
            AgentHostEndpoint.DefaultPort,
            "test-token");
        return (editorService, endpoint);
    }
}
