using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Controls.Styling.Themes;
using Beutl.Graphics;
using Beutl.Html;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

/// <summary>
/// What the editor shows of the download of the browser that draws HTML clips, which starts by itself when a page needs it: how far it
/// got, in the title bar's status, and why it failed.
/// </summary>
[TestFixture]
public sealed class HtmlRendererInstallStatusTests
{
    private const long Megabyte = 1024 * 1024;

    private static CefInstallStatus Downloading(long done, long total)
        => new(CefInstallState.Installing, new CefInstallProgress(CefInstallStage.Downloading, done, total));

    [AvaloniaTest]
    public void The_status_says_how_far_the_download_got()
    {
        HtmlRendererStatus preparing = HtmlRendererStatus.From(new CefInstallStatus(
            CefInstallState.Installing, new CefInstallProgress(CefInstallStage.Preparing, 0, 300 * Megabyte)));
        HtmlRendererStatus downloading = HtmlRendererStatus.From(Downloading(75 * Megabyte, 300 * Megabyte));
        HtmlRendererStatus verifying = HtmlRendererStatus.From(new CefInstallStatus(
            CefInstallState.Installing, new CefInstallProgress(CefInstallStage.Verifying, 300 * Megabyte, 300 * Megabyte)));
        HtmlRendererStatus extracting = HtmlRendererStatus.From(new CefInstallStatus(
            CefInstallState.Installing, new CefInstallProgress(CefInstallStage.Extracting, 0, 300 * Megabyte)));
        HtmlRendererStatus failed = HtmlRendererStatus.From(new CefInstallStatus(CefInstallState.Failed, default, "The server answered HTTP 503."));
        HtmlRendererStatus idle = HtmlRendererStatus.From(CefInstallStatus.Idle);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preparing, Is.EqualTo(new HtmlRendererStatus(Strings.HtmlRendererPreparing, IsBusy: true)));
            Assert.That(downloading.IsBusy, Is.True);
            Assert.That(downloading.Progress, Is.EqualTo(0.25).Within(1e-9));
            Assert.That(downloading.Text, Is.EqualTo(string.Format(Strings.HtmlRendererDownloading, "75", "300")));
            Assert.That(verifying, Is.EqualTo(new HtmlRendererStatus(Strings.HtmlRendererVerifying, IsBusy: true)));
            Assert.That(extracting, Is.EqualTo(new HtmlRendererStatus(Strings.HtmlRendererExtracting, IsBusy: true)));
            Assert.That(failed.IsFailed, Is.True);
            Assert.That(failed.IsBusy, Is.False);
            Assert.That(failed.Text, Is.EqualTo(string.Format(Strings.HtmlRendererInstallFailed, "The server answered HTTP 503.")));
            Assert.That(idle.IsActive, Is.False, "Nothing is shown when nothing is downloaded.");
        }
    }

    // The same reason is told once, however often a page that needs the browser tries the download again.
    [AvaloniaTest]
    public void A_failed_download_is_told_with_its_reason_once_until_a_download_works()
    {
        var statuses = new Subject<CefInstallStatus>();
        using var notifications = new NotificationCapture();
        using var notifier = new HtmlRendererInstallNotifier(statuses, notifications);

        statuses.OnNext(Downloading(10 * Megabyte, 300 * Megabyte));
        Assert.That(notifications.All, Is.Empty, "Nobody is told that a download goes on; the status shows it.");

        statuses.OnNext(new CefInstallStatus(CefInstallState.Failed, default, "The server answered HTTP 503."));
        Notification first = notifications.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Type, Is.EqualTo(NotificationType.Error));
            Assert.That(first.Title, Is.EqualTo(Strings.HtmlRendererTitle));
            Assert.That(first.Message, Is.EqualTo(string.Format(Strings.HtmlRendererInstallFailed, "The server answered HTTP 503.")));
        }

        // The page that needs the browser tries again after the delay, and fails the same way.
        statuses.OnNext(Downloading(0, 300 * Megabyte));
        statuses.OnNext(new CefInstallStatus(CefInstallState.Failed, default, "The server answered HTTP 503."));
        Assert.That(notifications.All, Has.Count.EqualTo(1), "The same reason is not told again.");

        statuses.OnNext(Downloading(0, 300 * Megabyte));
        statuses.OnNext(new CefInstallStatus(CefInstallState.Failed, default, "There is no room left on the disk."));
        Assert.That(notifications.All, Has.Count.EqualTo(2), "Another reason is news.");

        // A download that works clears it, so a failure after that is told.
        statuses.OnNext(CefInstallStatus.Idle);
        statuses.OnNext(new CefInstallStatus(CefInstallState.Failed, default, "There is no room left on the disk."));
        Assert.That(notifications.All, Has.Count.EqualTo(3));

        notifier.Dispose();
        statuses.OnNext(new CefInstallStatus(CefInstallState.Failed, default, "Another one."));
        Assert.That(notifications.All, Has.Count.EqualTo(3), "A notifier that is disposed tells nobody.");
    }

    [AvaloniaTest]
    public async Task The_title_bar_shows_the_download_and_then_the_reason_it_failed()
    {
        var renderer = new ReactivePropertySlim<HtmlRendererStatus>(HtmlRendererStatus.Idle);
        (EditorService editorService, AgentHostEndpoint endpoint) = CreateServices();
        await using (endpoint)
        {
            using var status = new TitleBarStatusViewModel(
                Observable.Return(false),
                editorService,
                endpoint,
                Observable.Return<AuthenticatedUser?>(null),
                Observable.Return(AiJobMonitorSnapshot.Empty),
                CreateJobKinds(),
                () => { },
                htmlRendererStatus: renderer);
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.None));
                Assert.That(status.HtmlRenderer.Value.IsActive, Is.False);
                Assert.That(status.ToolTip.Value, Is.EqualTo(StatusStrings.Title));
            }

            renderer.Value = HtmlRendererStatus.From(Downloading(100 * Megabyte, 300 * Megabyte));
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.HtmlRenderer));
                Assert.That(status.RendererProgress.Value, Is.EqualTo(1d / 3).Within(1e-9));
                Assert.That(status.ToolTip.Value, Does.Contain(Strings.HtmlRendererTitle).And.Contain(status.HtmlRenderer.Value.Text!));
            }

            renderer.Value = HtmlRendererStatus.From(new CefInstallStatus(CefInstallState.Failed, default, "The server answered HTTP 503."));
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.None), "Nothing runs, so nothing moves.");
                Assert.That(status.RendererProgress.Value, Is.Null);
                Assert.That(status.HtmlRenderer.Value.IsFailed, Is.True);
                Assert.That(status.HtmlRenderer.Value.Text, Does.Contain("HTTP 503"));
            }

            renderer.Value = HtmlRendererStatus.Idle;
            Dispatcher.UIThread.RunJobs();
            Assert.That(status.HtmlRenderer.Value.IsActive, Is.False);
        }
    }

    [AvaloniaTest]
    public async Task The_popup_has_a_row_for_the_download_with_its_progress_and_one_for_its_failure()
    {
        ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
        var renderer = new ReactivePropertySlim<HtmlRendererStatus>(HtmlRendererStatus.From(Downloading(112 * Megabyte, 336 * Megabyte)));
        (EditorService editorService, AgentHostEndpoint endpoint) = CreateServices();
        await using (endpoint)
        {
            using var status = new TitleBarStatusViewModel(
                Observable.Return(false),
                editorService,
                endpoint,
                Observable.Return<AuthenticatedUser?>(null),
                Observable.Return(AiJobMonitorSnapshot.Empty),
                CreateJobKinds(),
                () => { },
                htmlRendererStatus: renderer);
            Dispatcher.UIThread.RunJobs();
            var view = new TitleBarStatusView { DataContext = status, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
            var window = new Window { Width = 420, Height = 640, Content = view };
            using var host = new ControlHost(window);
            var button = view.FindControl<Button>("StatusButton")!;
            var flyout = (Flyout)button.Flyout!;

            flyout.ShowAt(button);
            HeadlessTestHelpers.Render(3);
            Control presenter = flyout.Popup.Child!;
            ProgressBar bar = presenter.GetVisualDescendants().OfType<ProgressBar>().Single(b => b.Maximum == 1);
            string shown = string.Join('\n', presenter.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bar.IsEffectivelyVisible, Is.True);
                Assert.That(bar.IsIndeterminate, Is.False);
                Assert.That(bar.Value, Is.EqualTo(1d / 3).Within(1e-9));
                Assert.That(bar.Bounds.Width, Is.LessThanOrEqualTo(((Control)bar.Parent!).Bounds.Width), "The bar does not stick out of the column of the text.");
                Assert.That(bar.Bounds.X, Is.Zero);
                Assert.That(shown, Does.Contain(Strings.HtmlRendererTitle).And.Contain(status.HtmlRenderer.Value.Text!));
            }

            HeadlessCapture.SaveIfRequested(presenter, "HtmlRenderer", "status-downloading");

            renderer.Value = HtmlRendererStatus.From(new CefInstallStatus(
                CefInstallState.Failed, default, "The server answered HTTP 503 from https://cef-builds.spotifycdn.com/."));
            Dispatcher.UIThread.RunJobs();
            HeadlessTestHelpers.Render(3);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bar.IsEffectivelyVisible, Is.False, "A failed download has no progress to show.");
                Assert.That(
                    string.Join('\n', presenter.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text)),
                    Does.Contain("HTTP 503"));
            }

            HeadlessCapture.SaveIfRequested(presenter, "HtmlRenderer", "status-failed");

            renderer.Value = HtmlRendererStatus.Idle;
            Dispatcher.UIThread.RunJobs();
            HeadlessTestHelpers.Render(3);
            Assert.That(
                presenter.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text),
                Has.None.EqualTo(Strings.HtmlRendererTitle),
                "Without a download the row is not there.");
            flyout.Hide();
        }
    }

    // The page that needs the browser finds it missing, so it is downloaded in the background; the editor, which drew the frames
    // before without the page, is told when it is there, and draws them again.
    [AvaloniaTest]
    public async Task An_open_editor_draws_its_frames_again_once_the_browser_is_installed()
    {
        if (!CefInstaller.IsSupported)
        {
            Assert.Ignore("CEF is not offered for this operating system and processor, so there is nothing to install.");
        }

        string? overridden = Environment.GetEnvironmentVariable(CefInstallation.OverrideVariable);
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, null);
        string home = Directory.CreateTempSubdirectory("html-renderer-install-").FullName;
        var app = (TestApp)Application.Current!;
        CefInstallService original = app.HtmlRendererInstall;
        using CefInstallService service = FakeCefInstallation.CreateService(home);
        try
        {
            await TestReset.ResetShellAsync();
            app.HtmlRendererInstall = service;
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-renderer-install");
            FrameCacheManager cache = editor.FrameCacheManager.Value;
            bool enabled = cache.IsEnabled;
            cache.IsEnabled = true;
            try
            {
                AddCachedFrame(cache, 7);
                var installed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                service.Installed += () => installed.TrySetResult();
                Assert.That(CachedFrameExists(cache, 7), Is.True);

                CefInstallResult answer = service.Start();
                await installed.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await HeadlessTestHelpers.WaitUntilAsync(() => !CachedFrameExists(cache, 7), TimeSpan.FromSeconds(5));

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(answer.Installed, Is.False, "The page that asked was told that it is drawn when CEF is installed.");
                    Assert.That(CachedFrameExists(cache, 7), Is.False, "The frames drawn without the page are not kept.");
                }
            }
            finally
            {
                cache.Clear();
                cache.IsEnabled = enabled;
            }
        }
        finally
        {
            app.HtmlRendererInstall = original;
            Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, overridden);
            Directory.Delete(home, recursive: true);
        }
    }

    private static void AddCachedFrame(FrameCacheManager cache, int frame)
    {
        using Ref<Bitmap> bitmap = Ref<Bitmap>.Create(new Bitmap(16, 16));
        cache.Add(frame, bitmap);
    }

    private static bool CachedFrameExists(FrameCacheManager cache, int frame)
    {
        if (!cache.TryGet(frame, out Ref<Bitmap>? cached))
        {
            return false;
        }

        cached.Dispose();
        return true;
    }

    // A frame that is saved is an output: the page it draws is not left empty for want of the browser, which is downloaded meanwhile.
    [AvaloniaTest]
    public async Task Saving_a_frame_waits_for_the_browser_before_it_draws_the_page_of_an_HTML_clip()
    {
        string page = Directory.CreateTempSubdirectory("html-save-frame-").FullName;
        File.WriteAllText(Path.Combine(page, "index.html"), "<!doctype html><html><body></body></html>");
        var browser = new RecordingBrowser();
        await TestReset.ResetShellAsync();
        IHtmlPageProvider? previous = TestShell.Decoders.HtmlPages;
        TestShell.Decoders.HtmlPages = browser;
        try
        {
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-save-frame");
            await TestShell.AddElementAsync(
                editor, () => new HtmlClip { Source = { Value = HtmlSource.Open(page) } }, MediaTime.Zero, MediaTime.FromSeconds(1));
            // The preview has drawn its frame by now; the saved frame is at twice the scale, which is another page of the browser.
            HeadlessTestHelpers.Settle();
            browser.Clear();

            using Bitmap frame = await editor.Player.DrawFrameAtScale(2f);

            // The preview may draw its own frame meanwhile, which does not ask the browser to get ready; the saved frame does, once, and draws
            // the page when it is.
            string[] events = browser.Events;
            int asked = Array.IndexOf(events, "prepare asked");
            int prepared = Array.IndexOf(events, "prepared");
            string said = $"The browser was asked: {string.Join(", ", events)}";
            using (Assert.EnterMultipleScope())
            {
                Assert.That(asked, Is.GreaterThanOrEqualTo(0), said);
                Assert.That(prepared, Is.GreaterThan(asked), said);
                Assert.That(Array.IndexOf(events, "drawn", prepared + 1), Is.GreaterThan(prepared), "The page is drawn once the browser is ready. " + said);
                Assert.That(events.Count(e => e == "prepare asked"), Is.EqualTo(1), said);
            }
        }
        finally
        {
            TestShell.Decoders.HtmlPages = previous;
            Directory.Delete(page, recursive: true);
        }
    }

    // The wait for a download can last a minute, and the person can seek meanwhile: the frame that is saved is still the one at the playhead
    // when it was asked for, and not the one it has moved to.
    [AvaloniaTest]
    public async Task Saving_a_frame_saves_the_time_it_was_asked_for_when_the_playhead_moves_during_the_wait_for_the_browser()
    {
        string page = Directory.CreateTempSubdirectory("html-save-frame-time-").FullName;
        File.WriteAllText(Path.Combine(page, "index.html"), "<!doctype html><html><body></body></html>");
        var download = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var browser = new RecordingBrowser { Download = download.Task };
        await TestReset.ResetShellAsync();
        IHtmlPageProvider? previous = TestShell.Decoders.HtmlPages;
        TestShell.Decoders.HtmlPages = browser;
        try
        {
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-save-frame-time");
            await TestShell.AddElementAsync(
                editor, () => new HtmlClip { Source = { Value = HtmlSource.Open(page) } }, MediaTime.Zero, MediaTime.FromSeconds(4));
            editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(1);
            HeadlessTestHelpers.Settle();
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(1)), "The playhead is where the frame is asked for.");
            browser.Clear();

            Task<Bitmap> saving = editor.Player.DrawFrameAtScale(2f);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => browser.Events.Contains("prepare asked"), message: "The saved frame did not wait for the browser.");
            // The download is under way, and the person seeks to another time.
            editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(3);
            HeadlessTestHelpers.Settle();
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(3)), "The playhead moved during the wait.");
            download.SetResult();
            using Bitmap frame = await saving;

            // The preview draws the time it moved to at its own scale; the saved frame is at twice that, on a page of its own.
            double[] saved = [.. browser.Draws.Where(draw => draw.Scale == 2f).Select(draw => draw.Seconds)];
            Assert.That(saved, Is.EqualTo(new[] { 1.0 }).Within(1e-6), "The saved frame is drawn at the time it was asked for: " + string.Join(", ", browser.Draws));
        }
        finally
        {
            TestShell.Decoders.HtmlPages = previous;
            Directory.Delete(page, recursive: true);
        }
    }

    // Draws every page as an opaque frame, and says in what order it was asked to get ready and to draw.
    private sealed class RecordingBrowser : IHtmlPageProvider
    {
        private readonly List<string> _events = [];
        private readonly List<(float Scale, double Seconds)> _draws = [];

        /// <summary>When given, getting ready for an output ends when it does, as a download that is still under way does.</summary>
        public Task? Download { get; init; }

        public bool NeedsPreparationForOutput => true;

        /// <summary>The scale and the time of each page drawn.</summary>
        public (float Scale, double Seconds)[] Draws
        {
            get
            {
                lock (_events)
                {
                    return [.. _draws];
                }
            }
        }

        public string[] Events
        {
            get
            {
                lock (_events)
                {
                    return [.. _events];
                }
            }
        }

        public void Clear()
        {
            lock (_events)
            {
                _events.Clear();
                _draws.Clear();
            }
        }

        public async ValueTask PrepareForOutputAsync(CancellationToken cancellationToken)
        {
            Record("prepare asked");
            await (Download?.WaitAsync(cancellationToken) ?? Task.Delay(100, cancellationToken));
            Record("prepared");
        }

        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) => new Page(request, Record);

        private void Record(string name, float scale = 0, double seconds = 0)
        {
            lock (_events)
            {
                _events.Add(name);
                if (name == "drawn")
                {
                    _draws.Add((scale, seconds));
                }
            }
        }

        private sealed class Page(HtmlPageRequest request, Action<string, float, double> record) : IHtmlPage
        {
            public bool HasFrameContract => false;

            public double? Duration => null;

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken)
            {
                record("drawn", request.DeviceScaleFactor, seconds);
                var bitmap = new Bitmap(
                    (int)(request.Width * request.DeviceScaleFactor),
                    (int)(request.Height * request.DeviceScaleFactor),
                    BitmapColorType.Bgra8888,
                    BitmapAlphaType.Premul,
                    BitmapColorSpace.Srgb);
                bitmap.GetPixelSpan<uint>().Fill(0xFFFF8800u);
                return bitmap;
            }

            public void Dispose()
            {
            }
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
            UnavailableAgentAiBackend.Instance,
            AgentHostEndpoint.DefaultPort,
            "test-token");
        return (editorService, endpoint);
    }

    private static IAiJobKindRegistry CreateJobKinds()
    {
        var jobKinds = new Mock<IAiJobKindRegistry>();
        jobKinds.Setup(registry => registry.GetStatus(It.IsAny<AiJob>()))
            .Returns(new AiJobStatusSemantics(isTerminal: true, shouldPoll: false));
        return jobKinds.Object;
    }
}
