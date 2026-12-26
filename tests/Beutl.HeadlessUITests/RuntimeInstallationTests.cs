using System.Diagnostics.CodeAnalysis;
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
using Beutl.Audio;
using Beutl.Controls.Styling.Themes;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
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
        _components = new RuntimeComponentManager(_home, () =>
            new FakeServer(_ => throw new AssertionException("Nothing is to be downloaded."))
        );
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
                Observable.Return(false),
                editorService,
                endpoint,
                Observable.Return<AuthenticatedUser?>(null),
                components: _components
            );
            Dispatcher.UIThread.RunJobs();
            Assert.That(
                (status.Activities.Value, status.HasInstallations.Value, status.ToolTip.Value),
                Is.EqualTo((TitleBarActivities.None, false, StatusStrings.Title))
            );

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

            installation.Fail(
                new RuntimeComponentException("503")
                {
                    Kind = RuntimeComponentFailureKind.ServerError,
                    Host = "example.com",
                    StatusCode = System.Net.HttpStatusCode.ServiceUnavailable,
                }
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => row.IsFailed.Value);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    status.Activities.Value,
                    Is.EqualTo(TitleBarActivities.None),
                    "Nothing runs, so nothing moves."
                );
                Assert.That(status.InstallProgress.Value, Is.Null);
                Assert.That(status.Installations.Single(), Is.SameAs(row));
                Assert.That(
                    row.Text.Value,
                    Is.EqualTo(string.Format(ComponentStrings.FailureServer, "example.com", 503))
                );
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
        failing.Fail(
            new RuntimeComponentException("No luck.")
            {
                Kind = RuntimeComponentFailureKind.Offline,
                Host = "api.nuget.org",
            }
        );
        (EditorService editorService, AgentHostEndpoint endpoint) = CreateServices();
        await using (endpoint)
        {
            using var status = new TitleBarStatusViewModel(
                Observable.Return(false),
                editorService,
                endpoint,
                Observable.Return<AuthenticatedUser?>(null),
                components: _components
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => status.Installations is [_, { IsFailed.Value: true }]);
            var view = new TitleBarStatusView
            {
                DataContext = status,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
            };
            var window = new Window
            {
                Width = 420,
                Height = 740,
                Content = view,
            };
            using var host = new ControlHost(window);
            var button = view.FindControl<Button>("StatusButton")!;
            var flyout = (Flyout)button.Flyout!;
            flyout.ShowAt(button);
            HeadlessTestHelpers.Render(3);
            Control presenter = flyout.Popup.Child!;
            presenter
                .GetVisualDescendants()
                .OfType<ScrollViewer>()
                .First(viewer => viewer.MaxHeight == 640)
                .ScrollToEnd();
            HeadlessTestHelpers.Render(3);

            ProgressBar[] bars =
            [
                .. presenter.GetVisualDescendants().OfType<ProgressBar>().Where(bar => bar.IsEffectivelyVisible),
            ];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bars, Has.Length.EqualTo(1), "A failed installation has no progress to show.");
                Assert.That(bars[0].Value, Is.EqualTo(48d / 87).Within(1e-9));
                Assert.That(
                    VisibleText(presenter),
                    Is.SupersetOf(
                        new[]
                        {
                            "FFmpeg",
                            "Node.js",
                            ComponentStrings.Status_Label,
                            string.Format(ComponentStrings.FailureOffline, "api.nuget.org"),
                        }
                    )
                );
            }

            HeadlessCapture.SaveIfRequested(presenter, "RuntimeInstallation", "status");

            Button cancel = presenter
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(item => item.IsEffectivelyVisible && ToolTip.GetTip(item) as string == Strings.Cancel);
            HeadlessTestHelpers.Click(cancel);
            await HeadlessTestHelpers.WaitUntilAsync(() => status.Installations.Count == 1);
            Assert.That(first.Start().Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Declined));
            Button retry = presenter
                .GetVisualDescendants()
                .OfType<HyperlinkButton>()
                .Single(item => item.IsEffectivelyVisible && item.Content as string == ComponentStrings.Retry);
            failing.Finish();
            HeadlessTestHelpers.Click(retry);
            await HeadlessTestHelpers.WaitUntilAsync(() => status.Installations.Count == 0);
            HeadlessTestHelpers.Render(3);
            Assert.That(
                VisibleText(presenter),
                Has.None.EqualTo(ComponentStrings.Status_Label),
                "Without an installation the rows are not there."
            );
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
        installation.Fail(new RuntimeComponentException("A third one."));
        using (notifier.Pause())
            await installer.InstallAsync(reinstall: false, CancellationToken.None);
        int whilePaused = notifications.All.Count;
        await installer.EnsureInstalledAsync(CancellationToken.None);
        int afterPause = notifications.All.Count;

        using (Assert.EnterMultipleScope())
        {
            Assert.That((first.Type, first.Title), Is.EqualTo((NotificationType.Error, "FFmpeg")));
            Assert.That(first.Message, Is.EqualTo(string.Format(ComponentStrings.InstallFailed, "No luck.")));
            Assert.That((afterSame, afterOther, afterUser, whilePaused, afterPause), Is.EqualTo((1, 2, 3, 3, 4)));
        }

        installation.Finish();
        first.Actions!.Single().Callback();
        await HeadlessTestHelpers.WaitUntilAsync(() => installer.Start().IsInstalled);
    }

    [AvaloniaTest]
    public async Task What_the_start_installed_is_told_and_what_was_there_is_not()
    {
        var component = new FakeComponent(Path.Combine(_home, "ffmpeg"))
        {
            Name = "FFmpeg",
            When = RuntimeComponentAutoInstall.AtStartup,
        };
        RuntimeComponentInstaller installer = _components.Register(component);
        using var notifications = new NotificationCapture();
        using var notifier = new RuntimeComponentNotifier(_components, notifications);

        await installer.EnsureInstalledAsync(CancellationToken.None);
        await HeadlessTestHelpers.WaitUntilAsync(() => notifications.All.Count == 1);
        Notification told = notifications.Single();
        // Found after a while, as by a program that has to be started.
        component.Looking = Task.Delay(20);
        await installer.EnsureInstalledAsync(CancellationToken.None);
        await Task.Delay(50);

        Assert.That(
            (told.Type, told.Title, told.Message),
            Is.EqualTo((NotificationType.Success, "FFmpeg", ComponentStrings.InstallSucceeded))
        );
        Assert.That(notifications.All, Has.Count.EqualTo(1));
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

    [AvaloniaTest]
    public async Task An_open_editor_draws_its_frames_again_once_a_decoder_can_open_more()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("installation-decoders");

        await AssertDrawsAgainAsync(editor, () => TestShell.Decoders.Invalidate());
    }

    // As at the first start, when FFmpeg is still downloaded while the user drops a video.
    [AvaloniaTest]
    public async Task A_dropped_file_that_nothing_can_open_waits_for_the_decoder_that_is_being_installed()
    {
        var installation = new Installation();
        var decoder = new LateDecoder();
        FakeComponent component = installation.Of(_home, "FFmpeg", RuntimeComponentRefresh.Media);
        await TestReset.ResetShellAsync();
        RuntimeComponentInstaller installer = TestShell.Components.Register(component);
        TestShell.Decoders.Register(decoder);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        string file = Path.Combine(_home, "video.late");
        File.WriteAllText(file, "x");
        try
        {
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("installation-import");
            var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
            var description = new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(1),
                0,
                new ElementSource.File(file)
            );
            installer.Start();
            await installation.ReportAsync(0, Megabyte);

            Task<ElementAddResult> adding = adder.AddAsync([description], CancellationToken.None).AsTask();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                notifications.All.Any(item => item.Message == ComponentStrings.ImportWaits)
            );
            bool wasAddedMeanwhile = adding.IsCompleted;
            decoder.CanOpen = true;
            installation.End();
            ElementAddResult added = await adding.WaitAsync(TimeSpan.FromSeconds(10));
            decoder.CanOpen = false;
            ElementAddResult refused = await adder.AddAsync([description], CancellationToken.None);

            Assert.That(wasAddedMeanwhile, Is.False);
            Assert.That(added.IsSuccess, Is.True, added.Failure?.ToString());
            Assert.That(refused.IsSuccess, Is.False, "Without an installation there is nothing to wait for.");
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
            TestShell.Components.Unregister(component);
        }
    }

    // The software can be there by the time that nothing could open the file.
    [AvaloniaTest]
    public async Task A_dropped_file_is_tried_again_when_the_installation_ended_while_it_was_looked_at()
    {
        var installation = new Installation();
        FakeComponent component = installation.Of(_home, "FFmpeg", RuntimeComponentRefresh.Media);
        await TestReset.ResetShellAsync();
        RuntimeComponentInstaller installer = TestShell.Components.Register(component);
        var decoder = new LateDecoder();
        bool hasEnded = false;
        decoder.Failing = () =>
        {
            installation.End();
            hasEnded = SpinWait.SpinUntil(() => !installer.Status.IsBusy, TimeSpan.FromSeconds(10));
            decoder.CanOpen = true;
        };
        TestShell.Decoders.Register(decoder);
        string file = Path.Combine(_home, "video.late");
        File.WriteAllText(file, "x");
        try
        {
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("installation-import-race");
            var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
            installer.Start();
            await installation.ReportAsync(0, Megabyte);

            ElementAddResult added = await adder.AddAsync(
                [new ElementDescription(MediaTime.Zero, MediaTime.FromSeconds(1), 0, new ElementSource.File(file))],
                CancellationToken.None
            );

            Assert.That(
                hasEnded,
                Is.True,
                "The installation has to end before the file is known to be one that nothing can open."
            );
            Assert.That(added.IsSuccess, Is.True, added.Failure?.ToString());
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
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

            await HeadlessTestHelpers.WaitUntilAsync(
                () => !Exists(),
                TimeSpan.FromSeconds(5),
                "The frames drawn without it are kept."
            );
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

    private static string[] VisibleText(Control root) =>
        [
            .. root.GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible)
                .Select(text => text.Text ?? ""),
        ];

    // An installation that goes on and ends as the test has it.
    private sealed class Installation
    {
        private readonly TaskCompletionSource<RuntimeComponentInstallContext> _started = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeComponent Of(
            string home,
            string name,
            RuntimeComponentRefresh affects = RuntimeComponentRefresh.None
        ) =>
            new(Path.Combine(home, name), name)
            {
                Name = name,
                Affects = affects,
                Installing = (context, token) =>
                {
                    _started.TrySetResult(context);
                    return _end.Task.WaitAsync(token);
                },
            };

        public async Task ReportAsync(long done, long total) =>
            (await _started.Task.WaitAsync(TimeSpan.FromSeconds(10))).Report(
                new RuntimeComponentProgress(RuntimeComponentInstallStage.Downloading, done, total)
            );

        public void Fail(Exception exception)
        {
            if (!_end.TrySetException(exception))
                _end = CreateFailed(exception);
        }

        // The one that is under way ends.
        public void End() => _end.TrySetResult();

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

    private sealed class LateDecoder : IDecoderInfo
    {
        public bool CanOpen { get; set; }

        public Action? Failing { get; set; }

        public string Name => "late";

        public MediaReader? Open(string file, MediaOptions options)
        {
            if (CanOpen)
                return new Reader();
            Failing?.Invoke();
            return null;
        }

        public IEnumerable<string> VideoExtensions() => [".late"];

        public IEnumerable<string> AudioExtensions() => [];
    }

    private sealed class Reader : MediaReader
    {
        public override VideoStreamInfo VideoInfo { get; } =
            new("test", 30, new PixelSize(16, 16), new Rational(30, 1));

        public override AudioStreamInfo AudioInfo => throw new NotSupportedException();

        public override bool HasVideo => true;

        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = null;
            return false;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }

    private static (EditorService EditorService, AgentHostEndpoint Endpoint) CreateServices()
    {
        var editorService = new EditorService(
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            (_, _) => { },
            TestShell
                .CreateEditorServices()
                .Add<Beutl.Configuration.GlobalConfiguration>(() => TestShell.Configuration),
            TestShell.Sessions
        );
        var endpoint = new AgentHostEndpoint(
            new ProjectService(
                new Beutl.Configuration.ViewConfig(),
                TestShell.FontManager,
                TestShell.Notifications,
                TestShell.Sessions
            ),
            editorService,
            AgentHostEndpoint.DefaultPort,
            "test-token"
        );
        return (editorService, endpoint);
    }
}
