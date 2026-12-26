using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Extensibility;
using Beutl.Pages.SettingsPages;
using Beutl.ViewModels.Dock;
using Beutl.ViewModels.SettingsPages;
using Moq;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class BrowserReviewLifecycleTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ClearingContextDetachesOldSubscriptionsAndAllowsReuse(bool invalidObject)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var first = new WebBrowserTabViewModel(
            TestShell.CreateEditorContextMock().Object,
            new Uri("https://first.example/"),
            profile
        );
        using var second = new WebBrowserTabViewModel(
            TestShell.CreateEditorContextMock().Object,
            new Uri("https://second.example/")
        );
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (true, null, false));
        try
        {
            view.DataContext = first;
            view.DataContext = invalidObject ? new object() : null;
            profile.UpdateSettings(BrowserSearchEngine.Bing, true, true);
            var addressBox = view.FindControl<WebBrowserAddressBox>("AddressTextBox")!;
            Assert.That(addressBox.SuggestionsEnabled, Is.False);
            Assert.That(await addressBox.SuggestionProvider("query", CancellationToken.None), Is.Empty);
            Assert.That(view.FindControl<ContentControl>("WebViewHost")!.Content, Is.Null);
            first.Dispose();
            view.DataContext = second;
            Assert.That(addressBox.SuggestionsEnabled, Is.True);
            Assert.That(view.FindControl<ContentControl>("WebViewHost")!.Content, Is.TypeOf<NativeWebView>());
            Assert.That(
                ((NativeWebView)view.FindControl<ContentControl>("WebViewHost")!.Content!).Source,
                Is.EqualTo(second.CurrentUri)
            );
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [AvaloniaTest]
    [TestCase("https://example.com/")]
    [TestCase("search words")]
    public void MissingRuntimeKeepsItsGuidanceWhenNavigationIsRequested(string address)
    {
        using var vm = new WebBrowserTabViewModel(TestShell.CreateEditorContextMock().Object);
        using var view = new WebBrowserTabView(
            _ => throw new AssertionException("No runtime"),
            () => (false, "missing runtime", true)
        );
        view.DataContext = vm;
        vm.Address.Value = address;
        view.NavigateFromAddress();
        Assert.That(vm.IsLoading.Value, Is.False);
        Assert.That(vm.ErrorMessage.Value, Does.Contain("missing runtime"));
        Assert.That(vm.IsLinuxRuntimeHelpVisible.Value, Is.True);
    }

    [AvaloniaTest]
    [TestCase("https://user:password@example.com/", false)]
    [TestCase("https://user:password@example.com/", true)]
    [TestCase("file:///tmp/media.html", false)]
    [TestCase("file:///tmp/media.html", true)]
    [TestCase("data:text/html,hello", false)]
    [TestCase("data:text/html,hello", true)]
    [TestCase("custom:open", false)]
    [TestCase("custom:open", true)]
    public void UnsupportedNativeNavigationIsCanceled(string address, bool includesSubframes)
    {
        var safe = new Uri("https://safe.example/");
        using var vm = new WebBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, safe);
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: includesSubframes
        );
        view.DataContext = vm;
        var request = new WebViewNavigationStartingEventArgs { Request = new Uri(address) };
        view.OnNavigationStarted(null, request);
        Assert.That(request.Cancel, Is.True);
        Assert.That(vm.CurrentUri, Is.EqualTo(safe));
        Assert.That(vm.IsLoading.Value, Is.EqualTo(includesSubframes));
        if (includesSubframes)
            Assert.That(vm.ErrorMessage.Value, Is.Null);
    }

    [AvaloniaTest]
    [TestCase("blob:https://safe.example/object", true, true)]
    [TestCase("blob:null/generated", false, true)]
    [TestCase("blob:https://safe.example/object", true, false)]
    [TestCase("https://safe.example/policy", true, true)]
    public void GeneratedBlobNavigationIsLeftToWebKitOnLinux(string address, bool includesSubframes, bool adoptionHook)
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("The GTK policy decision is Linux-only.");
        var safe = new Uri("https://safe.example/");
        using var vm = new WebBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, safe);
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: includesSubframes,
            generatedDownloadAdoptionOverride: adoptionHook
        );
        view.DataContext = vm;
        vm.SetWebViewUnavailable("prior error", false);
        string? priorError = vm.ErrorMessage.Value;
        var request = new WebViewNavigationStartingEventArgs { Request = new Uri(address) };
        bool isBlob = address.StartsWith("blob:", StringComparison.OrdinalIgnoreCase);
        Button? seededOffer = isBlob ? null : SeedUnbackedDownloadOffer(view);

        view.OnNavigationStarted(null, request);
        Dispatcher.UIThread.RunJobs();

        bool leftUndecided = isBlob && includesSubframes && adoptionHook;
        Assert.Multiple(() =>
        {
            // WebKit turns the undecided policy decision into a download only when the Linux handler
            // can adopt it; otherwise WebKit would save the file outside the app's download flow.
            // A plain http request passes through either way, with the adoption hook installed or not.
            Assert.That(request.Cancel, Is.EqualTo(isBlob && !leftUndecided));
            Assert.That(vm.CurrentUri, Is.EqualTo(safe));
        });
        // A canceled or undecided blob decision must not clear an error the tab already showed.
        if (leftUndecided)
            Assert.That(vm.ErrorMessage.Value, Is.EqualTo(priorError));
        // A non-blob navigation reaches the normal path, which invalidates the pending offer
        // instead of leaving it stale; returning early in the blob guard would keep it shown.
        if (seededOffer != null)
            Assert.That(seededOffer.IsVisible, Is.False);
    }

    [AvaloniaTest, Platform("Linux"), SupportedOSPlatform("linux")]
    [TestCase("blob:https://safe.example/object")]
    public void BlobNavigationWithoutARegisteredHandlerIsCanceledOnLinux(string address)
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("The GTK policy decision is Linux-only.");
        var safe = new Uri("https://safe.example/");
        using var vm = new WebBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, safe);
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: true
        );
        view.DataContext = vm;
        var request = new WebViewNavigationStartingEventArgs { Request = new Uri(address) };

        view.OnNavigationStarted(null, request);

        Assert.Multiple(() =>
        {
            // No Linux handler is registered for the headless web view, so the registry lookup
            // reports no adoption and the blob decision stays canceled.
            Assert.That(request.Cancel, Is.True);
            Assert.That(vm.CurrentUri, Is.EqualTo(safe));
            Assert.That(LinuxBrowserDownloadHandler.IsGeneratedDownloadAdoptionAvailable(null), Is.False);
            Assert.That(
                LinuxBrowserDownloadHandler.IsGeneratedDownloadAdoptionAvailable(new NativeWebView()),
                Is.False
            );
        });
    }

    [AvaloniaTest, Platform("Linux"), SupportedOSPlatform("linux")]
    public void AdoptionRequiresALiveNonWpeHandlerWithTheDownloadHookOnLinux()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("The GTK policy decision is Linux-only.");
        Assert.Multiple(() =>
        {
            Assert.That(LinuxBrowserDownloadHandler.IsAdoptionAvailable(false, false, true, true), Is.True);
            Assert.That(LinuxBrowserDownloadHandler.IsAdoptionAvailable(true, false, true, true), Is.False);
            Assert.That(LinuxBrowserDownloadHandler.IsAdoptionAvailable(false, true, true, true), Is.False);
            Assert.That(LinuxBrowserDownloadHandler.IsAdoptionAvailable(false, false, false, true), Is.False);
            Assert.That(LinuxBrowserDownloadHandler.IsAdoptionAvailable(true, true, false, true), Is.False);
            Assert.That(
                LinuxBrowserDownloadHandler.IsAdoptionAvailable(false, false, true, false),
                Is.False,
                "Downloads need the response hook to stop a blob document before it replaces the tab."
            );
        });
    }

    [AvaloniaTest]
    public void NavigationWithNoRequestIsLeftAloneWhenAdoptionIsAvailableOnLinux()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("The GTK policy decision is Linux-only.");
        var safe = new Uri("https://safe.example/");
        using var vm = new WebBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, safe);
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: true,
            generatedDownloadAdoptionOverride: true
        );
        view.DataContext = vm;
        Button seededOffer = SeedUnbackedDownloadOffer(view);
        var request = new WebViewNavigationStartingEventArgs();

        view.OnNavigationStarted(null, request);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(request.Cancel, Is.False);
            Assert.That(vm.CurrentUri, Is.EqualTo(safe));
            Assert.That(seededOffer.IsVisible, Is.False);
        });
    }

    // Queues a download offer with no source behind it, as a page download link does, and shows it.
    private static Button SeedUnbackedDownloadOffer(WebBrowserTabView view)
    {
        view.OpensPageDownloadOptionsDirectly = false;
        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://safe.example/file.zip","name":"file.zip"}""",
            }
        );
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.True, "The seeded download offer is shown before navigation.");
        return confirm;
    }

    [AvaloniaTest]
    [TestCase("file:///tmp/media.html")]
    [TestCase("data:text/html,hello")]
    [TestCase("custom:open")]
    [TestCase("https://user:secret@safe.example/")]
    public void UnsupportedNewWindowRequestsAreHandled(string address)
    {
        var safe = new Uri("https://safe.example/");
        using var vm = new WebBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, safe);
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (true, null, false))
        {
            DataContext = vm,
        };
        vm.BeginNavigation(safe);
        var request = new WebViewNewWindowRequestedEventArgs { Request = new Uri(address) };
        view.OnNewWindowRequested(null, request);
        Assert.That(request.Handled, Is.True);
        Assert.That(vm.CurrentUri, Is.EqualTo(safe));
        Assert.That(vm.IsLoading.Value, Is.True);
        Assert.That(vm.ErrorMessage.Value, Is.Null);
    }

    [AvaloniaTest]
    public void FailedReparentingRestoresPreviouslyAcquiredScopes()
    {
        int restored = 0;
        using var first = new BeutlToolDockable(
            new WebBrowserTabViewModel(TestShell.CreateEditorContextMock().Object),
            null!
        )
        {
            ToolContent = new ReparentingContent(() => System.Reactive.Disposables.Disposable.Create(() => restored++)),
        };
        using var second = new BeutlToolDockable(
            new WebBrowserTabViewModel(TestShell.CreateEditorContextMock().Object),
            null!
        )
        {
            ToolContent = new ReparentingContent(() => throw new InvalidOperationException("detach failed")),
        };
        Assert.Throws<InvalidOperationException>(() => BeutlDockFactory.BeginToolContentReparenting(first, second));
        Assert.That(restored, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task CookieAvailabilityUpdatesExistingSettingsBindings()
    {
        Func<Task>? action = null;
        int cleared = 0;
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var vm = new BrowserSettingsPageViewModel(new BrowserProfile(Path.Combine(root, "profile.json")), () =>
            action
        );
        var page = new BrowserSettingsPage { DataContext = vm };
        var view = new NativeWebView();
        var window = new Window { Content = page };
        try
        {
            window.Show();
            var confirmation = page.GetVisualDescendants().OfType<CheckBox>().Single();
            Assert.That(vm.CanClearCookies, Is.False);
            Assert.That(confirmation.IsEnabled, Is.False);
            action = () =>
            {
                cleared++;
                return Task.CompletedTask;
            };
            BrowserWebViewRegistry.Register(view);
            Dispatcher.UIThread.RunJobs();
            Assert.That(vm.CanClearCookies, Is.True);
            Assert.That(confirmation.IsEnabled, Is.True);
            vm.CookieDeletionConfirmed.Value = true;
            await vm.ClearCookiesAsync();
            Assert.That(cleared, Is.EqualTo(1));
            action = null;
            BrowserWebViewRegistry.Unregister(view);
            Dispatcher.UIThread.RunJobs();
            Assert.That(vm.CanClearCookies, Is.False);
            Assert.That(confirmation.IsEnabled, Is.False);
        }
        finally
        {
            BrowserWebViewRegistry.Unregister(view);
            window.Close();
        }
    }

    [AvaloniaTest]
    public void FailedSettingsSaveRestoresTheEditingViewModel()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new BrowserSettingsPageViewModel(profile, () => null);
        try
        {
            profile.AddBookmark(new Uri("https://example.com/"), "Example");
            File.Delete(Path.Combine(root, "profile.json"));
            Directory.CreateDirectory(Path.Combine(root, "profile.json"));
            vm.SelectedEngineIndex.Value = 1;
            Assert.That(vm.SelectedEngineIndex.Value, Is.Zero);
            Assert.That(profile.Engine, Is.EqualTo(BrowserSearchEngine.Google));
            Assert.That(vm.Feedback.Value, Is.Not.Empty);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private sealed class ReparentingContent(Func<IDisposable> begin) : Control, IWebViewReparentingContent
    {
        public IDisposable BeginReparenting() => begin();
    }
}
