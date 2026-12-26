using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class WebBrowserDownloadTests
{
    private readonly DownloadTestDecoder _decoder = new();

    [SetUp]
    public void RegisterDownloadTestDecoder() => TestShell.Decoders.Register(_decoder);

    [TearDown]
    public void UnregisterDownloadTestDecoder() => TestShell.Decoders.Unregister(_decoder);

    // A view whose web views show the requested address, with the web view runtime available.
    // A view that reports subframe starts models macOS, whose delegate turns media responses into downloads.
    private static WebBrowserTabView CreateView(
        WebBrowserTabViewModel vm,
        bool? includesSubframes = null,
        Func<NativeWebView, Task<string?>>? getPageTitle = null,
        bool? reportsNavigationCommits = null
    ) =>
        new(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            getPageTitle: getPageTitle,
            navigationStartedIncludesSubframes: includesSubframes,
            handlesMediaResponsesNatively: includesSubframes == true ? true : null,
            reportsNavigationCommits: reportsNavigationCommits
        )
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void RebindingToTheSameNativeSourcePreservesTheCommittedPageForDownloads(bool navigationPending)
    {
        var page = new Uri("https://page.example/original");
        var next = new Uri("https://page.example/next");
        var media = new Uri("https://files.example/download?filename=Morning.mp3");
        var context = new BrowserEditorContext(new Scene());
        using var first = new WebBrowserTabViewModel(context, page);
        using var restored = new WebBrowserTabViewModel(context);
        var native = new NativeWebView { Source = page };
        using var view = new WebBrowserTabView(
            _ => native,
            () => (true, null, false),
            navigationStartedIncludesSubframes: true
        )
        {
            DataContext = first,
            OpensPageDownloadOptionsDirectly = false,
        };
        view.OnNativeNavigationCommitted(page);
        first.SetPageTitle(page, "Original page");

        Uri restoredUri = navigationPending ? next : page;
        if (navigationPending)
        {
            first.BeginNavigation(next);
            native.Source = next;
        }
        restored.ReadFromJson(new JsonObject { ["source"] = restoredUri.AbsoluteUri });
        view.DataContext = restored;
        Assert.That(native.Source, Is.EqualTo(restoredUri));

        view.OnNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));

        Assert.Multiple(() =>
        {
            Assert.That(restored.CurrentUri, Is.EqualTo(page));
            Assert.That(restored.Address.Value, Is.EqualTo(page.AbsoluteUri));
            Assert.That(restored.Header.Value, Is.EqualTo("Original page"));
            Assert.That(restored.IsLoading.Value, Is.False);
        });
        var saved = new JsonObject();
        restored.WriteToJson(saved);
        Assert.That(saved["source"]!.GetValue<string>(), Is.EqualTo(page.AbsoluteUri));
    }

    [AvaloniaTest]
    public async Task NativeDownloadResponseUsesItsFileNameAndKeepsTheFormPage()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var page = new Uri("https://page.example/bgm/detail/2445/download");
        var media = new Uri("https://files.example/download?filepath=bgm%2Faudio%2Ftrack.mp3&filename=Morning.mp3");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        var project = new Project { Uri = new Uri(Path.Combine(root, "project.bep")) };
        var scene = new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) };
        project.Items.Add(scene);
        var context = new BrowserEditorContext(scene);
        using var vm = new WebBrowserTabViewModel(context, page, profile);
        using var view = CreateView(vm, includesSubframes: true);
        view.OnNativeNavigationCommitted(page);
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        var window = new Window
        {
            Width = 320,
            Height = 600,
            Content = view,
        };
        try
        {
            window.Show();
            // Form POST followed by a redirect whose path has no media extension.
            view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = page });
            view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = media });
            view.OnNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
            Dispatcher.UIThread.RunJobs();
            var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
            Assert.That(confirm.IsVisible, Is.True);
            Assert.That(view.FindControl<Grid>("ToolPanel")!.IsVisible, Is.False);
            Assert.That(vm.CurrentUri, Is.EqualTo(page));
            Assert.That(vm.IsLoading.Value, Is.False);
            Assert.That(vm.ErrorMessage.Value, Is.Null);
            confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var options = (BrowserDownloadOptionsView)
                view.FindControl<ContentControl>("DownloadOptionsContent")!.Content!;
            Assert.That(options.FileName, Is.EqualTo("Morning.mp3"));
            Assert.That(options.CanImport, Is.True);
            options.FindControl<CheckBox>("AddToTimelineCheckBox")!.IsChecked = false;
            options
                .FindControl<Button>("ConfirmDownloadButton")!
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var download = profile.Downloads.Single();
            Assert.That(Path.GetFileName(download.FilePath), Is.EqualTo("Morning.mp3"));
            Assert.That(File.Exists(download.FilePath), Is.True);
            Assert.That(handler.Referrer, Is.Null);
            Assert.That(vm.CurrentUri, Is.EqualTo(page));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task CapturedNativeResponseSurvivesIframeActivityAndNeverReissuesItsRequest()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var page = new Uri("https://page.example/");
        var media = new Uri("https://files.example/download?token=already-consumed");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page, profile);
        using var view = CreateView(vm, includesSubframes: true);
        view.OnNativeNavigationCommitted(page);
        using var handler = new ExpiredDownloadHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadCookiesProvider = (_, _) =>
            throw new AssertionException("The captured response must use WebKit's original request.");
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        var source = new ResponseDownloadSource("Morning.mp3");
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        view.OnNativeDownloadRequested(media, "Morning.mp3", source);
        view.OnNavigationStarted(
            null,
            new WebViewNavigationStartingEventArgs { Request = new Uri("https://ads.example/frame") }
        );
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.True);
        Assert.That(source.IsDisposed, Is.False);
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(handler.Requests, Is.Zero);
        Assert.That(source.Saves, Is.EqualTo(1));
        Assert.That(source.IsDisposed, Is.True);
        Assert.That(File.ReadAllBytes(profile.Downloads.Single().FilePath), Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(vm.CurrentUri, Is.EqualTo(page));
    }

    // A form's POST answered with the file itself. WebKit hands that response over; nothing is requested again, now or
    // from the download history, and the form page stays the tab's page.
    [AvaloniaTest]
    public async Task PostResponseIsSavedFromTheEngineAndIsNeverRetried()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var page = new Uri("https://page.example/form");
        var endpoint = new Uri("https://page.example/post");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page, profile);
        using var view = CreateView(vm, includesSubframes: true);
        view.OnNativeNavigationCommitted(page);
        using var handler = new ExpiredDownloadHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadCookiesProvider = (_, _) =>
            throw new AssertionException("A POST response must not be requested again.");
        // Counted because a retry that got through would fail quietly at the cookie provider above, before any request.
        int optionRequests = 0;
        view.DownloadOptionsSelector = (_, _) =>
        {
            optionRequests++;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        };
        var source = new ResponseDownloadSource("Morning.mp3", "POST");
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        var window = new Window
        {
            Width = 640,
            Height = 640,
            Content = view,
        };
        try
        {
            window.Show();
            view.OnNativeNavigationStarted();
            view.OnNativeDownloadRequested(endpoint, "Morning.mp3", source);
            Dispatcher.UIThread.RunJobs();
            var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
            Assert.That(confirm.IsVisible, Is.True);
            confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            BrowserDownloadRecord record = profile.Downloads.Single();
            var saved = new JsonObject();
            vm.WriteToJson(saved);
            Assert.Multiple(() =>
            {
                Assert.That(handler.Requests, Is.Zero);
                Assert.That(source.Saves, Is.EqualTo(1));
                Assert.That(source.IsDisposed, Is.True);
                Assert.That(File.ReadAllBytes(record.FilePath), Is.EqualTo(new byte[] { 1, 2, 3 }));
                Assert.That(record.Url, Is.EqualTo(endpoint.AbsoluteUri));
                Assert.That(record.Method, Is.EqualTo("POST"));
                Assert.That(record.CanRequestAgain, Is.False);
                Assert.That(vm.CurrentUri, Is.EqualTo(page));
                Assert.That(saved["source"]!.GetValue<string>(), Is.EqualTo(page.AbsoluteUri));
            });

            // The history has no retry for it, and a retry that reaches the view anyway sends nothing.
            var menu = (FAMenuFlyout)view.FindControl<Button>("BrowserMenuButton")!.Flyout!;
            menu.Items.OfType<FAMenuFlyoutItem>()
                .Single(item => item.Text == Beutl.Language.Strings.BrowserDownloads)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Button retry = view.FindControl<ContentControl>("ToolPanelContent")!
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), Beutl.Language.Strings.BrowserRetry));
            Assert.That(retry.IsVisible, Is.False);
            retry.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(handler.Requests, Is.Zero);
            Assert.That(optionRequests, Is.EqualTo(1), "the retry never starts a download");
            Assert.That(profile.Downloads, Has.Count.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("dismiss")]
    [TestCase("replace")]
    [TestCase("navigate")]
    [TestCase("context")]
    [TestCase("dispose")]
    [TestCase("cancel-options")]
    public void UnconfirmedNativeResponsesAreReleased(string action)
    {
        var page = new Uri("https://page.example/");
        var media = new Uri("https://files.example/download");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: true);
        view.OnNativeNavigationCommitted(page);
        var source = new ResponseDownloadSource("First.mp3");
        view.DownloadOptionsSelector = (_, _) => Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        view.OnNativeDownloadRequested(media, "First.mp3", source);
        Dispatcher.UIThread.RunJobs();
        switch (action)
        {
            case "dismiss":
                view.FindControl<Button>("DismissDownloadStatusButton")!
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                break;
            case "replace":
                view.OnNativeDownloadRequested(media, "Second.mp3", new ResponseDownloadSource("Second.mp3"));
                break;
            case "navigate":
                view.OnNativeNavigationStarted();
                break;
            case "context":
                view.DataContext = null;
                break;
            case "dispose":
                view.Dispose();
                break;
            case "cancel-options":
                view.FindControl<Button>("ConfirmPageDownloadButton")!
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                break;
        }
        Dispatcher.UIThread.RunJobs();
        Assert.That(source.IsDisposed, Is.True);
        Assert.That(source.Saves, Is.Zero);
    }

    [AvaloniaTest]
    [TestCase("address", false)]
    [TestCase("address", true)]
    [TestCase("redirect", false)]
    [TestCase("redirect", true)]
    [TestCase("blank", false)]
    [TestCase("blank", true)]
    [TestCase("restored", false)]
    [TestCase("restored", true)]
    [TestCase("committed", false)]
    [TestCase("committed", true)]
    public void NativeDownloadsRestoreTheLastLoadedPage(string navigation, bool openOptions)
    {
        var page = navigation is "blank" or "restored"
            ? WebBrowserTabViewModel.BlankPage
            : new Uri("https://page.example/original");
        var media = new Uri("https://files.example/download?filename=Morning.mp3");
        var initial = navigation == "redirect" ? new Uri("https://page.example/generate") : media;
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        if (navigation == "restored")
            vm.ReadFromJson(new JsonObject { ["source"] = initial.AbsoluteUri });
        using var view = CreateView(vm, includesSubframes: true);
        int optionsOpened = 0;
        view.DownloadOptionsSelector = (_, _) =>
        {
            optionsOpened++;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        if (navigation != "restored")
        {
            if (navigation == "committed")
                view.OnNativeNavigationCommitted(page);
            else
                vm.CompleteNavigation(page, true, page != WebBrowserTabViewModel.BlankPage, false);
            if (page != WebBrowserTabViewModel.BlankPage)
                vm.SetPageTitle(page, "Original page");
            vm.Address.Value = initial.AbsoluteUri;
            view.NavigateFromAddress();
        }
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = initial });
        if (initial != media)
            view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = media });
        view.OnNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        Dispatcher.UIThread.RunJobs();

        void AssertDisplayedPage()
        {
            Assert.That(vm.CurrentUri, Is.EqualTo(page));
            Assert.That(vm.Address.Value, Is.EqualTo(WebBrowserTabViewModel.FormatAddress(page)));
            Assert.That(
                vm.Header.Value,
                Is.EqualTo(page == WebBrowserTabViewModel.BlankPage ? Beutl.Language.Strings.NewTab : "Original page")
            );
            Assert.That(vm.HasWebAddress.Value, Is.EqualTo(page != WebBrowserTabViewModel.BlankPage));
            Assert.That(vm.IsLoading.Value, Is.False);
            Assert.That(vm.ErrorMessage.Value, Is.Null);
            Assert.That(vm.AddressSuggestions, Does.Not.Contain(media.AbsoluteUri));
            var saved = new JsonObject();
            vm.WriteToJson(saved);
            Assert.That(saved["source"]!.GetValue<string>(), Is.EqualTo(WebBrowserTabViewModel.FormatAddress(page)));
        }

        AssertDisplayedPage();
        var button = view.FindControl<Button>(
            openOptions ? "ConfirmPageDownloadButton" : "DismissDownloadStatusButton"
        )!;
        Assert.That(button.IsVisible, Is.True);
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.That(optionsOpened, Is.EqualTo(openOptions ? 1 : 0));
        AssertDisplayedPage();
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void NativeDownloadsDoNotHideLaterNavigationFailures(bool retrySameUri)
    {
        var page = new Uri("https://page.example/");
        var media = new Uri("https://files.example/download");
        var next = retrySameUri ? media : new Uri("https://failed.example/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: false);
        view.OnNativeNavigationCommitted(page);
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = media });
        view.OnWindowsNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = media, IsSuccess = false }
        );
        Assert.That(vm.CurrentUri, Is.EqualTo(page));
        Assert.That(vm.ErrorMessage.Value, Is.Null);

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = false });
        Assert.That(vm.CurrentUri, Is.EqualTo(next));
        Assert.That(vm.IsLoading.Value, Is.False);
        Assert.That(vm.ErrorMessage.Value, Is.EqualTo(Beutl.Language.Strings.WebPageLoadFailed));
    }

    [AvaloniaTest]
    public void NativeDownloadFromFormSuppressesOnlyItsNavigationFailure()
    {
        var page = new Uri("https://page.example/form");
        var action = new Uri("https://page.example/generate");
        var file = new Uri("https://cdn.example.net/signed?token=temporary");
        var next = new Uri("https://failed.example/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: false);
        view.OnNativeNavigationCommitted(page);

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = action });
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = file });
        view.OnWindowsNativeDownloadRequested(file, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = file, IsSuccess = false });
        Dispatcher.UIThread.RunJobs();
        Assert.That(vm.CurrentUri, Is.EqualTo(page));
        Assert.That(vm.ErrorMessage.Value, Is.Null);
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = false });
        Assert.That(vm.CurrentUri, Is.EqualTo(next));
        Assert.That(vm.ErrorMessage.Value, Is.EqualTo(Beutl.Language.Strings.WebPageLoadFailed));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void OverlappingNativeDownloadsSuppressOnlyTheirNavigationFailures(bool sameUri)
    {
        var page = new Uri("https://page.example/form");
        var firstAction = new Uri("https://page.example/first");
        var secondAction = sameUri ? firstAction : new Uri("https://page.example/second");
        var firstFile = new Uri("https://files.example/first?token=one");
        var secondFile = sameUri ? firstFile : new Uri("https://files.example/second?token=two");
        var next = new Uri("https://failed.example/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: false);
        view.OnNativeNavigationCommitted(page);

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = firstAction });
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = firstFile });
        view.OnWindowsNativeDownloadRequested(firstFile, "First.mp3", new ResponseDownloadSource("First.mp3"));
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = secondAction });
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = secondFile });
        view.OnWindowsNativeDownloadRequested(secondFile, "Second.mp3", new ResponseDownloadSource("Second.mp3"));
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });

        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = firstFile, IsSuccess = false }
        );
        Assert.That(vm.CurrentUri, Is.EqualTo(next));
        Assert.That(vm.IsLoading.Value, Is.True);
        Assert.That(vm.ErrorMessage.Value, Is.Null);
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = secondFile, IsSuccess = false }
        );
        Assert.That(vm.CurrentUri, Is.EqualTo(next));
        Assert.That(vm.IsLoading.Value, Is.True);
        Assert.That(vm.ErrorMessage.Value, Is.Null);

        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = false });
        Assert.That(vm.CurrentUri, Is.EqualTo(next));
        Assert.That(vm.ErrorMessage.Value, Is.EqualTo(Beutl.Language.Strings.WebPageLoadFailed));
    }

    [AvaloniaTest]
    public void SubframeDownloadDoesNotSuppressLaterNavigationToTheSameUri()
    {
        var page = new Uri("https://page.example/");
        var media = new Uri("https://files.example/download");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: false);
        view.OnNativeNavigationCommitted(page);

        // WebView2 raises DownloadStarting for an iframe without starting a top-level navigation.
        view.OnWindowsNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = media });
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = media, IsSuccess = false }
        );

        Assert.That(vm.CurrentUri, Is.EqualTo(media));
        Assert.That(vm.ErrorMessage.Value, Is.EqualTo(Beutl.Language.Strings.WebPageLoadFailed));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void ConcurrentIframeDownloadSurvivesParentNavigationCompletion(bool success)
    {
        var page = new Uri("https://page.example/");
        var next = new Uri("https://page.example/next");
        var media = new Uri("https://files.example/download");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: false);
        view.OnNativeNavigationCommitted(page);
        var source = new ResponseDownloadSource("Morning.mp3");

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
        view.OnWindowsNativeDownloadRequested(media, "Morning.mp3", source);
        Assert.That(vm.IsLoading.Value, Is.True);
        Assert.That(source.IsDisposed, Is.False);
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = success }
        );
        Assert.That(source.IsDisposed, Is.False, "The native response must survive the parent completion.");
        Dispatcher.UIThread.RunJobs();

        Assert.That(source.IsDisposed, Is.False);
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo(media.AbsoluteUri));
        view.DataContext = null;
        Assert.That(source.IsDisposed, Is.True);
    }

    [AvaloniaTest]
    public void ConcurrentIframeDownloadsAreOfferedInOrder()
    {
        var page = new Uri("https://page.example/");
        var next = new Uri("https://page.example/next");
        var firstUri = new Uri("https://files.example/first");
        var secondUri = new Uri("https://files.example/second");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: false);
        view.OnNativeNavigationCommitted(page);
        var first = new ResponseDownloadSource("First.mp3");
        var second = new ResponseDownloadSource("Second.mp3");

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
        view.OnWindowsNativeDownloadRequested(firstUri, "First.mp3", first);
        view.OnWindowsNativeDownloadRequested(secondUri, "Second.mp3", second);
        Assert.Multiple(() =>
        {
            Assert.That(first.IsDisposed, Is.False);
            Assert.That(second.IsDisposed, Is.False);
        });

        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = true });
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo(firstUri.AbsoluteUri));
        Assert.That(second.IsDisposed, Is.False);

        view.FindControl<Button>("DismissDownloadStatusButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.That(first.IsDisposed, Is.True);
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo(secondUri.AbsoluteUri));
        Assert.That(second.IsDisposed, Is.False);

        view.DataContext = null;
        Assert.That(second.IsDisposed, Is.True);
    }

    [AvaloniaTest]
    public void ConcurrentIframeDownloadsSurviveAnotherPageNavigation()
    {
        var page = new Uri("https://page.example/");
        var next = new Uri("https://page.example/next");
        var later = new Uri("https://page.example/later");
        var firstUri = new Uri("https://files.example/first");
        var secondUri = new Uri("https://files.example/second");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: false);
        var first = new ResponseDownloadSource("First.mp3");
        var second = new ResponseDownloadSource("Second.mp3");

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
        view.OnWindowsNativeDownloadRequested(firstUri, "First.mp3", first);
        view.OnWindowsNativeDownloadRequested(secondUri, "Second.mp3", second);
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = true });
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo(firstUri.AbsoluteUri));

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = later });
        Assert.Multiple(() =>
        {
            Assert.That(first.IsDisposed, Is.False);
            Assert.That(second.IsDisposed, Is.False);
        });
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = later, IsSuccess = true });
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo(firstUri.AbsoluteUri));

        view.FindControl<Button>("DismissDownloadStatusButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.That(first.IsDisposed, Is.True);
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo(secondUri.AbsoluteUri));
        Assert.That(second.IsDisposed, Is.False);
        view.DataContext = null;
        Assert.That(second.IsDisposed, Is.True);
    }

    [AvaloniaTest]
    public void NativeDownloadDuringActiveOptionsFlowIsOfferedNext()
    {
        var page = new Uri("https://page.example/");
        var firstUri = new Uri("https://files.example/first");
        var secondUri = new Uri("https://files.example/second");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm);
        var first = new ResponseDownloadSource("First.mp3");
        var second = new ResponseDownloadSource("Second.mp3");
        view.DownloadOptionsSelector = (_, _) =>
        {
            view.OnWindowsNativeDownloadRequested(secondUri, "Second.mp3", second);
            Assert.That(second.IsDisposed, Is.False);
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };

        view.OnWindowsNativeDownloadRequested(firstUri, "First.mp3", first);
        Dispatcher.UIThread.RunJobs();
        view.FindControl<Button>("ConfirmPageDownloadButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.That(first.IsDisposed, Is.True);
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo(secondUri.AbsoluteUri));
        Assert.That(second.IsDisposed, Is.False);
        view.DataContext = null;
        Assert.That(second.IsDisposed, Is.True);
    }

    [AvaloniaTest]
    public void DestroyingAnAdapterClearsItsPendingNativeDownloadPrompt()
    {
        var page = new Uri("https://page.example/");
        var media = new Uri("https://files.example/download");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm);
        var source = new ResponseDownloadSource("Morning.mp3");
        int optionsOpened = 0;
        view.DownloadOptionsSelector = (_, _) =>
        {
            optionsOpened++;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };

        view.OnWindowsNativeDownloadRequested(media, "Morning.mp3", source);
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.True);

        typeof(WebBrowserTabView)
            .GetMethod(
                "OnAdapterDestroyed",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
            )!
            .Invoke(view, [null, null]);
        Assert.That(source.IsDisposed, Is.True);
        Assert.That(confirm.IsVisible, Is.False);
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.That(optionsOpened, Is.Zero);
    }

    [AvaloniaTest]
    public void CompletedParentNavigationExpiresAnOverlappingIframeDownloadMarker()
    {
        var page = new Uri("https://page.example/");
        var next = new Uri("https://page.example/next");
        var media = next;
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: false);
        view.OnNativeNavigationCommitted(page);

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
        view.OnWindowsNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = true });
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = media });
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = media, IsSuccess = false }
        );

        Assert.That(vm.CurrentUri, Is.EqualTo(media));
        Assert.That(vm.ErrorMessage.Value, Is.EqualTo(Beutl.Language.Strings.WebPageLoadFailed));
    }

    [AvaloniaTest]
    public void ConcurrentIframeDownloadDoesNotHideParentNavigationFailure()
    {
        var page = new Uri("https://page.example/");
        var next = new Uri("https://page.example/next");
        var media = new Uri("https://files.example/download");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: false);
        view.OnNativeNavigationCommitted(page);

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
        view.OnWindowsNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = false });

        Assert.That(vm.CurrentUri, Is.EqualTo(next));
        Assert.That(vm.ErrorMessage.Value, Is.EqualTo(Beutl.Language.Strings.WebPageLoadFailed));
    }

    [AvaloniaTest]
    public void MacNativeDownloadDoesNotSuppressARealFailureToTheSameUri()
    {
        var page = new Uri("https://page.example/");
        var media = new Uri("https://files.example/download");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: false);
        view.OnNativeNavigationCommitted(page);

        view.OnNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = media });
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = media, IsSuccess = false }
        );

        Assert.That(vm.CurrentUri, Is.EqualTo(media));
        Assert.That(vm.ErrorMessage.Value, Is.EqualTo(Beutl.Language.Strings.WebPageLoadFailed));
    }

    [AvaloniaTest]
    public void NewWebViewDoesNotInheritAnOldDownloadFailure()
    {
        var page = new Uri("https://page.example/");
        var media = new Uri("https://files.example/download");
        var nativeViews = new List<NativeWebView>();
        using var first = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var second = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = new WebBrowserTabView(
            uri =>
            {
                var native = new NativeWebView { Source = uri };
                nativeViews.Add(native);
                return native;
            },
            () => (true, null, false),
            navigationStartedIncludesSubframes: false
        )
        {
            DataContext = first,
            OpensPageDownloadOptionsDirectly = false,
        };

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = media });
        view.OnWindowsNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        view.DataContext = null;
        view.DataContext = second;
        Assert.That(nativeViews, Has.Count.EqualTo(2));

        view.OnNavigationStarted(nativeViews[1], new WebViewNavigationStartingEventArgs { Request = media });
        view.OnNavigationCompleted(
            nativeViews[0],
            new WebViewNavigationCompletedEventArgs { Request = media, IsSuccess = false }
        );
        Assert.That(second.IsLoading.Value, Is.True);
        view.OnNavigationCompleted(
            nativeViews[1],
            new WebViewNavigationCompletedEventArgs { Request = media, IsSuccess = false }
        );

        Assert.That(second.CurrentUri, Is.EqualTo(media));
        Assert.That(second.ErrorMessage.Value, Is.EqualTo(Beutl.Language.Strings.WebPageLoadFailed));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void RepeatedNativeDownloadsPreserveTheNewestOffer(bool sameUri)
    {
        var page = new Uri("https://page.example/");
        var first = new Uri("https://files.example/download?id=1");
        var second = sameUri ? first : new Uri("https://files.example/download?id=2");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: true);
        view.OnNativeNavigationCommitted(page);
        view.OnNativeDownloadRequested(first, "First.mp3", new ResponseDownloadSource("First.mp3"));
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = second });
        view.OnNativeDownloadRequested(second, "Second.mp3", new ResponseDownloadSource("Second.mp3"));
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo(second.AbsoluteUri));
        Assert.That(vm.CurrentUri, Is.EqualTo(page));
        Assert.That(vm.ErrorMessage.Value, Is.Null);
    }

    [AvaloniaTest]
    public void DismissedAndDisposedViewsIgnoreNativeDownloadRequests()
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://page.example/")
        );
        using var view = CreateView(vm);
        var media = new Uri("https://files.example/download");
        view.OnNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        Dispatcher.UIThread.RunJobs();
        view.FindControl<Button>("DismissDownloadStatusButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        view.OnNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        // An ignored generated file releases the engine's transfer rather than leaving it waiting for a destination.
        var dismissedGenerated = new GeneratedDownloadSource("README.md", "# Beutl");
        view.OnGeneratedDownloadRequested(null, "README.md", dismissedGenerated);
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.False);
        Assert.That(dismissedGenerated.IsDisposed, Is.True);
        view.Dispose();
        view.OnNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        var lateGenerated = new GeneratedDownloadSource("README.md", "# Beutl");
        view.OnGeneratedDownloadRequested(null, "README.md", lateGenerated);
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.False);
        Assert.That(lateGenerated.IsDisposed, Is.True);
    }

    [AvaloniaTest]
    [TestCase("image.svg", false, null)]
    [TestCase("image.png", true, null)]
    [TestCase("video.mp4", true, null)]
    [TestCase("download", false, null)]
    [TestCase("pack.zip", false, null)]
    [TestCase("download", true, "Morning.mp3")]
    [TestCase("audio.mp3", true, "")]
    [TestCase("audio.mp3", true, " ")]
    public async Task DownloadOptionsOnlyEnableImportForSupportedFileTypes(
        string fileName,
        bool canImport,
        string? suggestedName
    )
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(
                new Scene { Uri = new Uri(Path.Combine(Path.GetTempPath(), "download-options.scene")) }
            )
        );
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };
        Task<WebBrowserTabView.BrowserDownloadOptions?> pending = view.ChooseDownloadOptionsAsync(
            new Uri("https://files.example/" + fileName),
            default,
            suggestedName
        );
        var options = (BrowserDownloadOptionsView)view.FindControl<ContentControl>("DownloadOptionsContent")!.Content!;
        Assert.That(options.CanImport, Is.EqualTo(canImport));
        Assert.That(options.FindControl<CheckBox>("AddToTimelineCheckBox")!.IsChecked, Is.EqualTo(canImport));
        view.CloseBrowserPanel();
        await pending;
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task DownloadReferrerPolicySurvivesConfirmationAndHistoryRetry(bool nativeResponse)
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://files.example/page"),
            profile
        );
        using var view = CreateView(vm);
        view.OnNativeNavigationCommitted(vm.CurrentUri);
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        view.DownloadCookiesProvider = (_, _) =>
            Task.FromResult<IReadOnlyList<Cookie>>([new("session", "value", "/", "files.example") { Secure = true }]);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        var window = new Window { Content = view };
        try
        {
            window.Show();
            if (nativeResponse)
                view.OnNativeDownloadRequested(
                    new Uri("https://files.example/download"),
                    "media.mp3",
                    new ResponseDownloadSource("media.mp3")
                );
            else
                view.OnWebMessageReceived(
                    null,
                    new WebMessageReceivedEventArgs
                    {
                        Body =
                            """{"kind":"beutl-download","url":"https://files.example/media.mp3","referrerPolicy":"no-referrer"}""",
                    }
                );
            Dispatcher.UIThread.RunJobs();
            view.FindControl<Button>("ConfirmPageDownloadButton")!
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(handler.Referrer, Is.Null);
            Assert.That(handler.CookieHeader, Is.EqualTo(nativeResponse ? null : "session=value"));
            Assert.That(profile.Downloads.Single().ReferrerPolicy, Is.EqualTo(BrowserReferrerPolicy.NoReferrer));
            completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var menu = (FAMenuFlyout)view.FindControl<Button>("BrowserMenuButton")!.Flyout!;
            menu.Items.OfType<FAMenuFlyoutItem>()
                .Single(item => item.Text == Beutl.Language.Strings.BrowserDownloads)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            view.FindControl<ContentControl>("ToolPanelContent")!
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), Beutl.Language.Strings.BrowserRetry))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(handler.Referrer, Is.Null);
            Assert.That(handler.CookieHeader, Is.EqualTo("session=value"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task DocumentReferrerPolicyFallsBackToOriginWithoutANativeHandler()
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://files.example/page"),
            profile
        );
        using var view = CreateView(vm);
        view.OnNativeNavigationCommitted(vm.CurrentUri);
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(temporary.Path, false));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        var window = new Window { Content = view };
        try
        {
            window.Show();
            view.OnWebMessageReceived(
                null,
                new WebMessageReceivedEventArgs
                {
                    Body =
                        """{"kind":"beutl-download","url":"https://files.example/media.mp3","referrerPolicy":"document"}""",
                }
            );
            Dispatcher.UIThread.RunJobs();
            var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
            Assert.That(confirm.IsVisible, Is.True);
            confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(handler.Referrer, Is.EqualTo(new Uri("https://files.example/")));
            Assert.That(profile.Downloads.Single().ReferrerPolicy, Is.EqualTo(BrowserReferrerPolicy.Origin));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task RestoredNativeDownloadPageAllowsCookiesForLaterLinks(
        bool hasCommittedPage,
        bool saveNativeDownload
    )
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var page = hasCommittedPage ? new Uri("https://files.example/page") : WebBrowserTabViewModel.BlankPage;
        var media = new Uri("https://files.example/download");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page, profile);
        using var view = CreateView(vm, includesSubframes: true);
        if (hasCommittedPage)
            view.OnNativeNavigationCommitted(page);
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (uri, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(
                uri == media && !saveNativeDownload ? null : new(root, false)
            );
        int cookieRequests = 0;
        view.DownloadCookiesProvider = (_, _) =>
        {
            cookieRequests++;
            return Task.FromResult<IReadOnlyList<Cookie>>([
                new("session", "private", "/", "files.example") { Secure = true },
            ]);
        };
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        vm.Address.Value = "https://files.example/generate";
        view.NavigateFromAddress();
        view.OnNativeDownloadRequested(media, "Morning.mp3", new ResponseDownloadSource("Morning.mp3"));
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if (saveNativeDownload)
        {
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(handler.CookieHeader, Is.Null);
            Assert.That(handler.Referrer, Is.Null);
            Assert.That(profile.Downloads.Single().ReferrerPolicy, Is.EqualTo(BrowserReferrerPolicy.NoReferrer));
        }
        Assert.That(cookieRequests, Is.Zero);

        completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://files.example/protected.mp3"}""",
            }
        );
        Dispatcher.UIThread.RunJobs();
        Assert.That(confirm.IsVisible, Is.True);
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(vm.CurrentUri, Is.EqualTo(page));
        Assert.That(cookieRequests, Is.EqualTo(hasCommittedPage ? 1 : 0));
        Assert.That(handler.CookieHeader, Is.EqualTo(hasCommittedPage ? "session=private" : null));
        Assert.That(handler.Referrer, Is.EqualTo(hasCommittedPage ? new Uri("https://files.example/") : null));
    }

    [AvaloniaTest]
    public async Task DownloadedSvgIsSavedWithoutAttemptingTimelineImport()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var context = new BrowserEditorContext(new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) });
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(context, WebBrowserTabViewModel.BlankPage, profile);
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };
        using var client = new HttpClient(new SvgHandler());
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, true));
        await view.DownloadMediaAsync(new Uri("https://files.example/movie.mp4"), null);
        var record = profile.Downloads.Single();
        Assert.That(Path.GetExtension(record.FilePath), Is.EqualTo(".svg"));
        Assert.That(File.Exists(record.FilePath), Is.True);
        Assert.That(context.Imported, Is.Empty);
        Assert.That(vm.CanAddDownloadedFile(record.FilePath), Is.False);
    }

    [AvaloniaTest]
    public async Task ADownloadedFileThatIsNotMediaIsSavedWithoutTimelineImport()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var context = new BrowserEditorContext(new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) });
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(context, WebBrowserTabViewModel.BlankPage, profile);
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };
        using var client = new HttpClient(new ArchiveHandler());
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, true));
        // The page names the file through its download attribute; the response only gives its type.
        await view.DownloadMediaAsync(new Uri("https://files.example/download?id=7"), "Sound pack.zip");
        var record = profile.Downloads.Single();
        Assert.That(Path.GetFileName(record.FilePath), Is.EqualTo("Sound pack.zip"));
        Assert.That(File.Exists(record.FilePath), Is.True);
        Assert.That(context.Imported, Is.Empty);
    }

    [AvaloniaTest]
    public async Task DownloadOptions_ReplacementAndCancellationDoNotDismissAnotherPanel()
    {
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()));
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.DataContext = vm;
        var uri = new Uri("https://example.com/video.mp4");
        var replacement = new TextBlock { Text = "History" };
        Task<WebBrowserTabView.BrowserDownloadOptions?> first = view.ChooseDownloadOptionsAsync(
            uri,
            CancellationToken.None
        );
        view.ShowBrowserPanel("History", replacement);
        Assert.That(await first, Is.Null);
        Assert.That(view.FindControl<ContentControl>("ToolPanelContent")!.Content, Is.SameAs(replacement));
        Assert.That(view.FindControl<Grid>("ToolPanel")!.IsVisible, Is.True);

        using var cancellation = new CancellationTokenSource();
        Task<WebBrowserTabView.BrowserDownloadOptions?> second = view.ChooseDownloadOptionsAsync(
            uri,
            cancellation.Token
        );
        cancellation.Cancel();
        Assert.That(await second, Is.Null);
        Assert.That(view.FindControl<Grid>("ToolPanel")!.IsVisible, Is.False);
        Assert.That(view.FindControl<Grid>("BrowserSurface")!.IsVisible, Is.True);

        Task<WebBrowserTabView.BrowserDownloadOptions?> third = view.ChooseDownloadOptionsAsync(
            uri,
            CancellationToken.None
        );
        view.Dispose();
        Assert.That(await third, Is.Null);
    }

    [AvaloniaTest]
    public async Task DownloadOptions_SurviveATabSwitchWithoutDeclining()
    {
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()));
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.DataContext = vm;
        var window = new Window
        {
            Content = view,
            Width = 480,
            Height = 640,
        };
        try
        {
            window.Show();
            Task<WebBrowserTabView.BrowserDownloadOptions?> pending = view.ChooseDownloadOptionsAsync(
                new Uri("https://example.com/video.mp4"),
                CancellationToken.None
            );
            Dispatcher.UIThread.RunJobs();
            var popup = view.FindControl<Popup>("DownloadOptionsPopup")!;
            Assert.That(popup.IsOpen, Is.True);

            // Switching away hides the popup but keeps the pending choice, as the panel hosted it before.
            window.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(popup.IsOpen, Is.False);
                Assert.That(pending.IsCompleted, Is.False);
            });

            // Switching back restores the popup over the same options.
            window.Content = view;
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(popup.IsOpen, Is.True);
                Assert.That(pending.IsCompleted, Is.False);
            });

            var options = (BrowserDownloadOptionsView)
                view.FindControl<ContentControl>("DownloadOptionsContent")!.Content!;
            options
                .FindControl<Button>("CancelDownloadOptionsButton")!
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.That(await pending, Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task OptionsPanel_OffersAllDestinationsAndRestoresBrowser()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var project = new Project { Uri = new Uri(Path.Combine(root, "project.bep")) };
        var scene = new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) };
        project.Items.Add(scene);
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(scene));
        var nativeView = new NativeWebView();
        using var view = new WebBrowserTabView(_ => nativeView, () => (true, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.DataContext = vm;
        var window = new Window { Content = view };
        // Picking a custom folder here updates the process-wide remembered folder; restore it for other tests.
        string? remembered = BrowserDownloadOptionsView.RememberedCustomDirectory;
        try
        {
            window.Show();
            string customDirectory = Path.Combine(root, "custom");
            foreach (int destination in new[] { 0, 1, 2 })
            {
                Task<WebBrowserTabView.BrowserDownloadOptions?> pending = view.ChooseDownloadOptionsAsync(
                    new Uri("https://example.com/media.mp4"),
                    CancellationToken.None
                );
                Dispatcher.UIThread.RunJobs();
                var content = (BrowserDownloadOptionsView)
                    view.FindControl<ContentControl>("DownloadOptionsContent")!.Content!;
                Assert.That(window.GetVisualDescendants().OfType<FAContentDialog>(), Is.Empty);
                var choice = content.FindControl<RadioButton>(
                    destination switch
                    {
                        0 => "ProjectDestination",
                        1 => "MaterialsDestination",
                        _ => "CustomDestination",
                    }
                )!;
                var checkbox = content.FindControl<CheckBox>("AddToTimelineCheckBox")!;
                Assert.That(checkbox.IsEnabled, Is.True);
                // The options float over the page instead of replacing it.
                Assert.That(view.FindControl<Grid>("BrowserSurface")!.IsVisible, Is.True);
                Assert.That(view.FindControl<Popup>("DownloadOptionsPopup")!.IsOpen, Is.True);
                choice.IsChecked = true;
                if (destination == 2)
                {
                    content.FolderPicker = () => Task.FromResult<string?>(customDirectory);
                    content
                        .FindControl<Button>("BrowseCustomDestinationButton")!
                        .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                }

                checkbox.IsChecked = destination == 0;
                content
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button => button.Name == "ConfirmDownloadButton")
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                var options = await pending.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(
                    options!.Directory,
                    Is.EqualTo(
                        destination switch
                        {
                            0 => Path.Combine(root, "resources", "downloads"),
                            1 => BeutlEnvironment.GetMaterialsDirectoryPath(),
                            _ => customDirectory,
                        }
                    )
                );
                Assert.That(options.AddToTimeline, Is.EqualTo(destination == 0));
                Assert.That(view.FindControl<Grid>("BrowserSurface")!.IsVisible, Is.True);
            }
        }
        finally
        {
            window.Close();
            BrowserDownloadOptionsView.RememberedCustomDirectory = remembered;
        }
    }

    [AvaloniaTest]
    public async Task Download_UsesChosenDirectoryAndOptionalTimelineImport()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        using var client = new HttpClient(new MediaHandler());
        var context = new BrowserEditorContext(new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) });
        using var vm = new WebBrowserTabViewModel(
            context,
            WebBrowserTabViewModel.BlankPage,
            new BrowserProfile(Path.Combine(root, "profile.json"))
        );
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (false, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.DataContext = vm;
        view.MediaDownloader = new BrowserMediaDownload(client);
        foreach (bool add in new[] { false, true })
        {
            string directory = Path.Combine(root, add ? "project" : "materials");
            view.DownloadOptionsSelector = (_, _) =>
                Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(directory, add));
            await view.DownloadMediaAsync(new Uri("https://example.com/video.mp4"), null);
            Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(1));
            Assert.That(context.Imported.Count, Is.EqualTo(add ? 1 : 0));
            if (add)
                Assert.That(((ElementSource.File)context.Imported[0].Source).FileName, Does.StartWith(directory));
        }

        view.DownloadOptionsSelector = (_, _) => Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        await view.DownloadMediaAsync(new Uri("https://example.com/canceled.mp4"), null);
        Assert.That(Directory.GetFiles(root, "*.mp4", SearchOption.AllDirectories), Has.Length.EqualTo(2));
        Assert.That(context.Imported, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task LinkDownloadsKeepTheInitiatingSiteWhileChoosingOptions()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var page = new Uri("https://soundeffect-lab.info/sound/button/?private=value#section");
        var context = new BrowserEditorContext(new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) });
        using var vm = new WebBrowserTabViewModel(
            context,
            page,
            new BrowserProfile(Path.Combine(root, "profile.json"))
        );
        using var view = CreateView(vm);
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        var options = new TaskCompletionSource<WebBrowserTabView.BrowserDownloadOptions?>();
        view.DownloadOptionsSelector = (_, _) => options.Task;
        var imported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.OnImport = () => imported.TrySetResult();
        var window = new Window { Content = view };
        try
        {
            window.Show();
            view.OnWebMessageReceived(
                null,
                new WebMessageReceivedEventArgs
                {
                    Body =
                        """{"kind":"beutl-download","url":"https://soundeffect-lab.info/sound/button/mp3/decision1.mp3","name":"sound.mp3"}""",
                }
            );
            Dispatcher.UIThread.RunJobs();
            view.FindControl<Button>("ConfirmPageDownloadButton")!
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            vm.CompleteNavigation(new Uri("https://elsewhere.example/"), true, false, false);
            options.SetResult(new(root, true));
            await imported.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(handler.Referrer, Is.EqualTo(new Uri("https://soundeffect-lab.info/")));
            Assert.That(vm.Profile.Downloads.Single().Referrer, Is.EqualTo("https://soundeffect-lab.info/"));

            var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            context.OnImport = () => retried.TrySetResult();
            view.DownloadOptionsSelector = (_, _) =>
                Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, true));
            var menu = (FAMenuFlyout)view.FindControl<Button>("BrowserMenuButton")!.Flyout!;
            menu.Items.OfType<FAMenuFlyoutItem>()
                .Single(item => item.Text == Beutl.Language.Strings.BrowserDownloads)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            view.FindControl<ContentControl>("ToolPanelContent")!
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), Beutl.Language.Strings.BrowserRetry))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await retried.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(context.Imported, Has.Count.EqualTo(2));
            Assert.That(handler.Referrer, Is.EqualTo(new Uri("https://soundeffect-lab.info/")));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void PageMessagesCannotOpenDownloadOptionsWithoutNativeConfirmation(bool anotherPanelOpen)
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://page.example/")
        );
        using var view = CreateView(vm);
        var existingContent = new TextBlock { Text = "Existing panel" };
        if (anotherPanelOpen)
            view.ShowBrowserPanel("Existing panel", existingContent);
        int optionsOpened = 0;
        Uri? requested = null;
        view.DownloadOptionsSelector = (uri, _) =>
        {
            requested = uri;
            optionsOpened++;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://files.example/movie.mp4","isTrusted":true}""",
            }
        );
        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://attacker.example/queued.mp4"}""",
            }
        );
        Dispatcher.UIThread.RunJobs();
        Assert.That(optionsOpened, Is.Zero);
        Assert.That(view.FindControl<Grid>("BrowserSurface")!.IsVisible, Is.EqualTo(!anotherPanelOpen));
        Assert.That(view.FindControl<Grid>("ToolPanel")!.IsVisible, Is.EqualTo(anotherPanelOpen));
        if (anotherPanelOpen)
            Assert.That(view.FindControl<ContentControl>("ToolPanelContent")!.Content, Is.SameAs(existingContent));
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.True);
        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://attacker.example/replacement.mp4"}""",
            }
        );
        Dispatcher.UIThread.RunJobs();
        Assert.That(
            view.FindControl<TextBlock>("DownloadProgressText")!.Text,
            Is.EqualTo("https://files.example/movie.mp4")
        );
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.That(optionsOpened, Is.EqualTo(1));
        Assert.That(requested, Is.EqualTo(new Uri("https://files.example/movie.mp4")));
        Assert.That(confirm.IsVisible, Is.False);
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.That(optionsOpened, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void EveryPageDownloadRequestOpensTheOptions()
    {
        var initial = new Uri("https://page.example/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), initial);
        using var view = CreateView(vm, getPageTitle: _ => Task.FromResult<string?>("Page"));
        view.OpensPageDownloadOptionsDirectly = true;
        view.PageScriptRunner = _ => Task.FromResult<string?>("true");
        var requested = new List<Uri>();
        view.DownloadOptionsSelector = (uri, _) =>
        {
            requested.Add(uri);
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        void Request(string url)
        {
            view.OnWebMessageReceived(
                null,
                new WebMessageReceivedEventArgs { Body = $$"""{"kind":"beutl-download","url":"{{url}}"}""" }
            );
            Dispatcher.UIThread.RunJobs();
        }

        Request("https://files.example/first.mp4");
        Assert.That(requested, Is.EqualTo(new[] { new Uri("https://files.example/first.mp4") }));
        Assert.That(confirm.IsVisible, Is.False);

        Request("https://files.example/second.mp4");
        Assert.That(requested, Has.Count.EqualTo(2));
        Assert.That(requested[^1], Is.EqualTo(new Uri("https://files.example/second.mp4")));
        Assert.That(confirm.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public void FilesQueuedWhileTheOptionsAreOpenWaitInTheNotificationAfterCancel()
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://page.example/")
        );
        using var view = CreateView(vm);
        view.OpensPageDownloadOptionsDirectly = true;
        var pending = new List<TaskCompletionSource<WebBrowserTabView.BrowserDownloadOptions?>>();
        view.DownloadOptionsSelector = (_, _) =>
        {
            var completion = new TaskCompletionSource<WebBrowserTabView.BrowserDownloadOptions?>();
            pending.Add(completion);
            return completion.Task;
        };
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;

        view.OnGeneratedDownloadRequested(null, "first.txt", new GeneratedDownloadSource("first.txt", "1"));
        Dispatcher.UIThread.RunJobs();
        Assert.That(pending, Has.Count.EqualTo(1));
        view.OnGeneratedDownloadRequested(null, "second.txt", new GeneratedDownloadSource("second.txt", "2"));
        view.OnGeneratedDownloadRequested(null, "third.txt", new GeneratedDownloadSource("third.txt", "3"));
        Dispatcher.UIThread.RunJobs();
        Assert.That(pending, Has.Count.EqualTo(1));

        pending[0].SetResult(null);
        Dispatcher.UIThread.RunJobs();
        Assert.That(pending, Has.Count.EqualTo(1));
        Assert.That(confirm.IsVisible, Is.True);
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo("second.txt"));

        // Dismissing the notification offers the next queued file there as well.
        view.FindControl<Button>("DismissDownloadStatusButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.That(pending, Has.Count.EqualTo(1));
        Assert.That(confirm.IsVisible, Is.True);
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo("third.txt"));
    }

    [AvaloniaTest]
    public void ResponsesFromEveryEngineWaitWhileTheOptionsAreOpen()
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://page.example/")
        );
        using var view = CreateView(vm);
        view.OpensPageDownloadOptionsDirectly = true;
        var pending = new List<TaskCompletionSource<WebBrowserTabView.BrowserDownloadOptions?>>();
        view.DownloadOptionsSelector = (_, _) =>
        {
            var completion = new TaskCompletionSource<WebBrowserTabView.BrowserDownloadOptions?>();
            pending.Add(completion);
            return completion.Task;
        };
        var first = new ResponseDownloadSource("first.bin");
        var second = new ResponseDownloadSource("second.bin");
        view.OnNativeDownloadRequested(new Uri("https://files.example/first.bin"), "first.bin", first);
        Dispatcher.UIThread.RunJobs();
        Assert.That(pending, Has.Count.EqualTo(1));
        view.OnNativeDownloadRequested(new Uri("https://files.example/second.bin"), "second.bin", second);
        Dispatcher.UIThread.RunJobs();
        Assert.That(second.IsDisposed, Is.False);

        pending[0].SetResult(null);
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        Assert.That(
            view.FindControl<TextBlock>("DownloadProgressText")!.Text,
            Is.EqualTo("https://files.example/second.bin")
        );
        Assert.That(second.IsDisposed, Is.False);
    }

    [AvaloniaTest]
    public void AFileQueuedBehindCanceledOptionsStaysInTheNotificationAcrossAPageLoad()
    {
        var initial = new Uri("https://page.example/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), initial);
        using var view = CreateView(vm, getPageTitle: _ => Task.FromResult<string?>("Page"));
        view.OpensPageDownloadOptionsDirectly = true;
        view.PageScriptRunner = _ => Task.FromResult<string?>("true");
        var pending = new List<TaskCompletionSource<WebBrowserTabView.BrowserDownloadOptions?>>();
        view.DownloadOptionsSelector = (_, _) =>
        {
            var completion = new TaskCompletionSource<WebBrowserTabView.BrowserDownloadOptions?>();
            pending.Add(completion);
            return completion.Task;
        };
        view.OnGeneratedDownloadRequested(null, "first.txt", new GeneratedDownloadSource("first.txt", "1"));
        Dispatcher.UIThread.RunJobs();
        view.OnGeneratedDownloadRequested(null, "second.txt", new GeneratedDownloadSource("second.txt", "2"));
        Dispatcher.UIThread.RunJobs();
        Assert.That(pending, Has.Count.EqualTo(1));

        // The queued file waits in the notification and stays there when the page finishes loading again. On Windows the
        // start of a load is always the page's own, never a frame's, so the file is held back until the page has loaded.
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = initial });
        pending[0].SetResult(null);
        Dispatcher.UIThread.RunJobs();
        Assert.That(
            view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible,
            Is.EqualTo(!OperatingSystem.IsWindows())
        );
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = initial, IsSuccess = true }
        );
        Dispatcher.UIThread.RunJobs();
        Assert.That(pending, Has.Count.EqualTo(1));
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo("second.txt"));
    }

    [AvaloniaTest]
    public void TheIgnoredNoticeClearsOnReloadEvenWhileTheOptionsAreOpen()
    {
        var initial = new Uri("https://page.example/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), initial);
        using var view = CreateView(vm, getPageTitle: _ => Task.FromResult<string?>("Page"));
        view.PageScriptRunner = _ => Task.FromResult<string?>("true");
        var pending = new TaskCompletionSource<WebBrowserTabView.BrowserDownloadOptions?>();
        view.DownloadOptionsSelector = (_, _) => pending.Task;
        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://files.example/movie.mp4"}""",
            }
        );
        Dispatcher.UIThread.RunJobs();
        view.FindControl<Button>("DismissDownloadStatusButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var statusPanel = view.FindControl<Grid>("DownloadStatusPanel")!;
        Assert.That(statusPanel.IsVisible, Is.True);

        // The user opens the options for the page itself, and the page reloads meanwhile.
        _ = view.DownloadMediaAsync(initial, null, initial);
        Dispatcher.UIThread.RunJobs();
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = initial, IsSuccess = true }
        );
        Assert.That(statusPanel.IsVisible, Is.False);
        pending.SetResult(null);
        Dispatcher.UIThread.RunJobs();
        Assert.That(statusPanel.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public void CancelingAPagesOptionsTwiceIgnoresItsRequestsUntilItReloads()
    {
        var initial = new Uri("https://page.example/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), initial);
        using var view = CreateView(vm, getPageTitle: _ => Task.FromResult<string?>("Page"));
        view.OpensPageDownloadOptionsDirectly = true;
        view.PageScriptRunner = _ => Task.FromResult<string?>("true");
        int optionsOpened = 0;
        view.DownloadOptionsSelector = (_, _) =>
        {
            optionsOpened++;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        var statusPanel = view.FindControl<Grid>("DownloadStatusPanel")!;
        void Request()
        {
            view.OnWebMessageReceived(
                null,
                new WebMessageReceivedEventArgs
                {
                    Body = """{"kind":"beutl-download","url":"https://files.example/movie.mp4"}""",
                }
            );
            Dispatcher.UIThread.RunJobs();
        }

        Request();
        Assert.That(optionsOpened, Is.EqualTo(1));
        Request();
        Assert.That(optionsOpened, Is.EqualTo(2));

        // A queued file is dropped along with the page's later requests.
        var queued = new GeneratedDownloadSource("queued.txt", "q");
        view.OnGeneratedDownloadRequested(null, "queued.txt", queued);
        Request();
        Assert.That(optionsOpened, Is.EqualTo(2));
        Assert.That(statusPanel.IsVisible, Is.True);
        Assert.That(
            view.FindControl<TextBlock>("DownloadStatusText")!.Text,
            Is.EqualTo(Beutl.Language.Strings.BrowserPageDownloadsIgnored)
        );
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.False);
        Assert.That(queued.IsDisposed, Is.True);

        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = initial, IsSuccess = true }
        );
        Assert.That(statusPanel.IsVisible, Is.False);
        Request();
        Assert.That(optionsOpened, Is.EqualTo(3));
    }

    [AvaloniaTest]
    public void OptionsCanceledAfterTheirPageWasLeftDoNotCountAgainstTheNextPage()
    {
        var initial = new Uri("https://page.example/");
        var next = new Uri("https://next.example/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), initial);
        using var view = CreateView(vm, getPageTitle: _ => Task.FromResult<string?>("Page"));
        view.OpensPageDownloadOptionsDirectly = true;
        view.PageScriptRunner = _ => Task.FromResult<string?>("true");
        var pending = new List<TaskCompletionSource<WebBrowserTabView.BrowserDownloadOptions?>>();
        view.DownloadOptionsSelector = (_, _) =>
        {
            var completion = new TaskCompletionSource<WebBrowserTabView.BrowserDownloadOptions?>();
            pending.Add(completion);
            return completion.Task;
        };
        void Request()
        {
            view.OnWebMessageReceived(
                null,
                new WebMessageReceivedEventArgs
                {
                    Body = """{"kind":"beutl-download","url":"https://files.example/movie.mp4"}""",
                }
            );
            Dispatcher.UIThread.RunJobs();
        }

        Request();
        Assert.That(pending, Has.Count.EqualTo(1));
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = true });
        pending[0].SetResult(null);
        Dispatcher.UIThread.RunJobs();

        // The next page's own first cancel is not its second.
        Request();
        Assert.That(pending, Has.Count.EqualTo(2));
        pending[1].SetResult(null);
        Dispatcher.UIThread.RunJobs();
        Request();
        Assert.That(pending, Has.Count.EqualTo(3));
        pending[2].SetResult(null);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaTest]
    public void APageDownloadRequestDoesNotReplaceAnOpenPanel()
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://page.example/")
        );
        using var view = CreateView(vm);
        view.OpensPageDownloadOptionsDirectly = true;
        var existingContent = new TextBlock { Text = "Existing panel" };
        view.ShowBrowserPanel("Existing panel", existingContent);
        int optionsOpened = 0;
        view.DownloadOptionsSelector = (_, _) =>
        {
            optionsOpened++;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        void Request(string url)
        {
            view.OnWebMessageReceived(
                null,
                new WebMessageReceivedEventArgs { Body = $$"""{"kind":"beutl-download","url":"{{url}}"}""" }
            );
            Dispatcher.UIThread.RunJobs();
        }

        Request("https://files.example/first.mp4");
        Assert.That(optionsOpened, Is.Zero);
        Assert.That(view.FindControl<ContentControl>("ToolPanelContent")!.Content, Is.SameAs(existingContent));
        Assert.That(confirm.IsVisible, Is.True);

        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.That(optionsOpened, Is.EqualTo(1));

        // Once the panel is closed, the next request opens the options again.
        view.CloseBrowserPanel();
        Request("https://files.example/second.mp4");
        Assert.That(optionsOpened, Is.EqualTo(2));
        Assert.That(confirm.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public void DismissingPageDownloadsSuppressesRepeatedRequestsUntilANewDocument()
    {
        var initial = new Uri("https://page.example/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), initial);
        using var view = CreateView(vm, getPageTitle: _ => Task.FromResult<string?>("Page"));
        view.PageScriptRunner = _ => Task.FromResult<string?>("true");
        void Request()
        {
            view.OnWebMessageReceived(
                null,
                new WebMessageReceivedEventArgs
                {
                    Body = """{"kind":"beutl-download","url":"https://files.example/movie.mp4"}""",
                }
            );
            Dispatcher.UIThread.RunJobs();
        }
        Request();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        view.FindControl<Button>("DismissDownloadStatusButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var statusPanel = view.FindControl<Grid>("DownloadStatusPanel")!;
        var statusText = view.FindControl<TextBlock>("DownloadStatusText")!;
        void AssertIgnored()
        {
            Assert.That(statusPanel.IsVisible, Is.True);
            Assert.That(statusText.Text, Is.EqualTo(Beutl.Language.Strings.BrowserPageDownloadsIgnored));
            Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.False);
        }
        AssertIgnored();
        Request();
        AssertIgnored();
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = initial, IsSuccess = false }
        );
        Request();
        AssertIgnored();
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = initial, IsSuccess = true }
        );
        Assert.That(statusPanel.IsVisible, Is.False);
        Request();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void LeavingThePageInvalidatesDownloadRequestsBeforeCompletion(bool typedAddress, bool queued)
    {
        var initial = new Uri("https://page.example/");
        var next = new Uri("https://next.example/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), initial);
        using var view = CreateView(vm, includesSubframes: typedAddress, getPageTitle: _ =>
            Task.FromResult<string?>("Page")
        );
        view.PageScriptRunner = _ => Task.FromResult<string?>("true");
        int optionsOpened = 0;
        view.DownloadOptionsSelector = (_, _) =>
        {
            optionsOpened++;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        void Request()
        {
            view.OnWebMessageReceived(
                null,
                new WebMessageReceivedEventArgs
                {
                    Body = """{"kind":"beutl-download","url":"https://files.example/movie.mp4"}""",
                }
            );
        }
        Request();
        if (!queued)
            Dispatcher.UIThread.RunJobs();
        if (typedAddress)
        {
            vm.Address.Value = next.AbsoluteUri;
            view.NavigateFromAddress();
        }
        else
            view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.False);
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.That(optionsOpened, Is.Zero);
        Request();
        Dispatcher.UIThread.RunJobs();
        Assert.That(confirm.IsVisible, Is.False);
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = false });
        Request();
        Dispatcher.UIThread.RunJobs();
        Assert.That(confirm.IsVisible, Is.True);
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = true });
        Request();
        Dispatcher.UIThread.RunJobs();
        Assert.That(confirm.IsVisible, Is.True);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task RedirectedMediaKeepsItsConfirmationAfterNavigationIsCanceled(bool showBeforeCompletion)
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://original.example/"),
            profile
        );
        using var view = CreateView(vm, includesSubframes: false);
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        int optionsOpened = 0;
        Uri? requested = null;
        view.DownloadOptionsSelector = (uri, _) =>
        {
            requested = uri;
            optionsOpened++;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        };
        view.DownloadCookiesProvider = (_, _) =>
            throw new AssertionException("The canceled navigation has no confirmed document origin.");
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        var intermediate = new Uri("https://redirect.example/download");
        var media = new Uri("https://files.example/movie.mp4");
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = intermediate });
        var redirect = new WebViewNavigationStartingEventArgs { Request = media };
        view.OnNavigationStarted(null, redirect);
        Assert.That(redirect.Cancel, Is.True);
        Assert.That(vm.IsLoading.Value, Is.False);
        if (showBeforeCompletion)
            Dispatcher.UIThread.RunJobs();
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = intermediate, IsSuccess = false }
        );
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.True);
        Assert.That(optionsOpened, Is.Zero);
        Assert.That(vm.ErrorMessage.Value, Is.Null);
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(optionsOpened, Is.EqualTo(1));
        Assert.That(requested, Is.EqualTo(media));
        Assert.That(handler.Referrer, Is.Null);
        Assert.That(handler.CookieHeader, Is.Null);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void AnotherMediaNavigationReplacesThePreviousDownloadOffer(bool firstOfferVisible)
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://original.example/")
        );
        using var view = CreateView(vm, includesSubframes: false);
        Uri? requested = null;
        view.DownloadOptionsSelector = (uri, _) =>
        {
            requested = uri;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        var first = new Uri("https://files.example/first.mp4");
        var second = new Uri("https://files.example/second.mp4");
        view.OnNavigationStarted(
            null,
            new WebViewNavigationStartingEventArgs { Request = new Uri("https://redirect.example/download") }
        );
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = first });
        if (firstOfferVisible)
            Dispatcher.UIThread.RunJobs();
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = second });
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = first, IsSuccess = false }
        );
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = second, IsSuccess = false }
        );
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.True);
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo(second.AbsoluteUri));
        Assert.That(requested, Is.Null);
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.That(requested, Is.EqualTo(second));
    }

    [AvaloniaTest]
    [TestCase("pending")]
    [TestCase("dismissed")]
    [TestCase("finished")]
    public async Task CanceledMediaCompletionPreservesTheDisplayedPage(string offerState)
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var page = new Uri("https://original.example/page");
        var media = new Uri("https://files.example/movie.mp4");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page, profile);
        using var view = CreateView(vm, includesSubframes: false);
        vm.CompleteNavigation(page, true, false, false);
        vm.SetPageTitle(page, "Original page");
        using var client = new HttpClient(new MediaHandler());
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = media });
        Dispatcher.UIThread.RunJobs();
        if (offerState == "dismissed")
            view.FindControl<Button>("DismissDownloadStatusButton")!
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        else if (offerState == "finished")
        {
            view.FindControl<Button>("ConfirmPageDownloadButton")!
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs { Request = media, IsSuccess = false }
        );
        Assert.That(vm.CurrentUri, Is.EqualTo(page));
        Assert.That(vm.Address.Value, Is.EqualTo(page.AbsoluteUri));
        Assert.That(vm.Header.Value, Is.EqualTo("Original page"));
        Assert.That(vm.IsLoading.Value, Is.False);
        Assert.That(vm.ErrorMessage.Value, Is.Null);
        var saved = new JsonObject();
        vm.WriteToJson(saved);
        Assert.That(saved["source"]!.GetValue<string>(), Is.EqualTo(page.AbsoluteUri));

        var next = new Uri("https://next.example/page");
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
        Assert.That(vm.IsLoading.Value, Is.True);
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = false });
        Assert.That(vm.CurrentUri, Is.EqualTo(next));
        Assert.That(vm.IsLoading.Value, Is.False);
        Assert.That(vm.ErrorMessage.Value, Is.Not.Empty);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void WithoutNativeMediaResponses_SubframeModeStillOffersMediaNavigationAsADownload(bool pageLinkLoading)
    {
        var page = new Uri("https://pixabay.com/videos/ocean-12345/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        // Linux reports subframe starts, but no native handler sees the media response.
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: true,
            handlesMediaResponsesNatively: false
        )
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };
        vm.CompleteNavigation(page, true, false, false);

        if (pageLinkLoading)
            view.OnNativeNavigationStarted();
        var subframe = new WebViewNavigationStartingEventArgs { Request = WebBrowserTabViewModel.BlankPage };
        view.OnNavigationStarted(null, subframe);
        var media = new WebViewNavigationStartingEventArgs
        {
            Request = new Uri("https://cdn.pixabay.com/video/2024/01/01/12345_large.mp4"),
        };
        view.OnNavigationStarted(null, media);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(subframe.Cancel, Is.False);
            Assert.That(media.Cancel, Is.True);
            Assert.That(vm.IsLoading.Value, Is.EqualTo(pageLinkLoading));
            Assert.That(vm.CurrentUri, Is.EqualTo(page));
            Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        });

        // The request may have come from a subframe, so it must not hide a later top-level failure.
        var next = new Uri("https://pixabay.com/videos/next/");
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = false });
        Assert.That(vm.ErrorMessage.Value, Is.EqualTo(Beutl.Language.Strings.WebPageLoadFailed));
    }

    [AvaloniaTest]
    public void WithoutNativeMediaResponses_AnAddressRedirectedToMediaSettlesIntoADownloadOffer()
    {
        var page = new Uri("https://pixabay.com/videos/ocean-12345/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: true,
            handlesMediaResponsesNatively: false
        )
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };
        vm.CompleteNavigation(page, true, false, false);
        vm.Address.Value = "https://pixabay.com/videos/download/12345/";
        view.NavigateFromAddress();
        Assert.That(vm.IsLoading.Value, Is.True);

        var redirect = new WebViewNavigationStartingEventArgs
        {
            Request = new Uri("https://cdn.pixabay.com/video/2024/01/01/12345_large.mp4"),
        };
        view.OnNavigationStarted(null, redirect);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(redirect.Cancel, Is.True);
            Assert.That(vm.IsLoading.Value, Is.False);
            Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        });
    }

    [AvaloniaTest]
    [TestCase("\"video/webm\"", true)]
    [TestCase("\"image/png\"", true)]
    [TestCase("\"text/html\"", false)]
    // The WebKitGTK adapter returns a script's string result without JSON quotes.
    [TestCase("video/mp4", true)]
    [TestCase(null, false)]
    public void WithoutNativeMediaResponses_AMediaPageWithoutAMediaExtensionOffersADownload(
        string? contentType,
        bool offered
    )
    {
        var media = new Uri("https://media.example/watch?id=1");
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://media.example/")
        );
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: true,
            handlesMediaResponsesNatively: false,
            getPageContentType: _ => Task.FromResult<string?>(contentType)
        )
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };

        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = media, IsSuccess = true });
        Dispatcher.UIThread.RunJobs();

        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.EqualTo(offered));
        if (offered)
            Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo(media.AbsoluteUri));
    }

    [AvaloniaTest]
    public void WithoutNativeMediaResponses_ATabsFirstNavigationRedirectedToMediaSettlesIntoADownloadOffer()
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://media.example/download/1/")
        );
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: true,
            handlesMediaResponsesNatively: false
        )
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };
        Assert.That(vm.IsLoading.Value, Is.True);

        var redirect = new WebViewNavigationStartingEventArgs { Request = new Uri("https://cdn.example/1.mp4") };
        view.OnNavigationStarted(null, redirect);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(redirect.Cancel, Is.True);
            Assert.That(vm.IsLoading.Value, Is.False);
            Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        });
    }

    [AvaloniaTest]
    public void WithoutNativeMediaResponses_APageWhoseTypeCannotBeReadOffersNothing()
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://media.example/")
        );
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: true,
            handlesMediaResponsesNatively: false,
            getPageContentType: _ =>
                Task.FromException<string?>(new InvalidOperationException("The document was replaced."))
        )
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };

        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs
            {
                Request = new Uri("https://media.example/watch?id=1"),
                IsSuccess = true,
            }
        );
        Dispatcher.UIThread.RunJobs();

        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public void WithoutNativeMediaResponses_AMediaPageCheckedAfterTheNextNavigationStartsOffersNothing()
    {
        var contentType = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://media.example/")
        );
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: true,
            handlesMediaResponsesNatively: false,
            getPageContentType: _ => contentType.Task
        )
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };

        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs
            {
                Request = new Uri("https://media.example/watch?id=1"),
                IsSuccess = true,
            }
        );
        view.OnNavigationStarted(
            null,
            new WebViewNavigationStartingEventArgs { Request = new Uri("https://media.example/next") }
        );
        contentType.SetResult("video/webm");
        Dispatcher.UIThread.RunJobs();

        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.False);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void WithoutNativeMediaResponses_AResponseWebKitCannotShowBecomesADownloadOffer(bool typedAddress)
    {
        var page = new Uri("https://assets.example/sounds/");
        var archive = new Uri("https://assets.example/download/pack.zip");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: true,
            handlesMediaResponsesNatively: false
        )
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };
        vm.CompleteNavigation(page, true, false, false);
        if (typedAddress)
        {
            vm.Address.Value = archive.AbsoluteUri;
            view.NavigateFromAddress();
            Assert.That(vm.IsLoading.Value, Is.True);
        }

        var start = new WebViewNavigationStartingEventArgs { Request = archive };
        view.OnNavigationStarted(null, start);
        // The Linux handler ignores the response, so the page stays and no navigation completes.
        view.OnNavigationResponseNotShown(archive, "Sound pack.zip");
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(start.Cancel, Is.False);
            Assert.That(vm.CurrentUri, Is.EqualTo(page));
            Assert.That(vm.Address.Value, Is.EqualTo(page.AbsoluteUri));
            Assert.That(vm.IsLoading.Value, Is.False);
            Assert.That(vm.ErrorMessage.Value, Is.Null);
            Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
            Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo(archive.AbsoluteUri));
        });

        // The file keeps the name WebKit read from the response.
        view.FindControl<Button>("ConfirmPageDownloadButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var options = (BrowserDownloadOptionsView)view.FindControl<ContentControl>("DownloadOptionsContent")!.Content!;
        Assert.That(options.FileName, Is.EqualTo("Sound pack.zip"));
        view.CloseBrowserPanel();
    }

    [AvaloniaTest]
    public async Task ADownloadPresentsTheWebViewUserAgent()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var page = new Uri("https://site.example/page");
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            page,
            new BrowserProfile(Path.Combine(root, "profile.json"))
        );
        using var view = CreateView(vm);
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        view.DownloadUserAgentProvider = _ => Task.FromResult<string?>("Beutl WebView");

        await view.DownloadMediaAsync(new Uri("https://site.example/audio.mp3"), null, page);

        Assert.That(handler.UserAgent, Is.EqualTo("Beutl WebView"));
    }

    [AvaloniaTest]
    public void WithNativeMediaResponses_ACompletedPageIsNotProbedForMedia()
    {
        bool probed = false;
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://media.example/")
        );
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: true,
            handlesMediaResponsesNatively: true,
            getPageContentType: _ =>
            {
                probed = true;
                return Task.FromResult<string?>("\"video/webm\"");
            }
        )
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };

        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs
            {
                Request = new Uri("https://media.example/watch?id=1"),
                IsSuccess = true,
            }
        );
        Dispatcher.UIThread.RunJobs();

        Assert.That(probed, Is.False);
    }

    [AvaloniaTest]
    public void RedirectedMediaDoesNotReenableDismissedPageRequests()
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://original.example/")
        );
        using var view = CreateView(vm, includesSubframes: false);
        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://files.example/movie.mp4"}""",
            }
        );
        Dispatcher.UIThread.RunJobs();
        view.FindControl<Button>("DismissDownloadStatusButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        view.OnNavigationStarted(
            null,
            new WebViewNavigationStartingEventArgs { Request = new Uri("https://redirect.example/download") }
        );
        var redirect = new WebViewNavigationStartingEventArgs { Request = new Uri("https://files.example/movie.mp4") };
        view.OnNavigationStarted(null, redirect);
        Dispatcher.UIThread.RunJobs();
        Assert.That(redirect.Cancel, Is.True);
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.False);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task DownloadsAfterAbortedNavigationOmitUncertainPageMetadata(bool stopped)
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var initial = new Uri("https://original.example/");
        var next = new Uri("https://failed.example/");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), initial, profile);
        using var view = CreateView(vm, includesSubframes: false, getPageTitle: _ => Task.FromResult<string?>("Page"));
        view.PageScriptRunner = _ => Task.FromResult<string?>("true");
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        view.DownloadCookiesProvider = (_, _) =>
            Task.FromResult<IReadOnlyList<Cookie>>([new("session", "private", "/", "files.example") { Secure = true }]);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://files.example/media.mp3"}""",
            }
        );
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.True);
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
        if (stopped)
        {
            vm.PrepareNavigationStop();
            view.OnNavigationStopped();
        }
        else
            view.OnNavigationCompleted(
                null,
                new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = false }
            );
        Assert.That(vm.IsLoading.Value, Is.False);
        Assert.That(confirm.IsVisible, Is.False);
        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://files.example/media.mp3"}""",
            }
        );
        Dispatcher.UIThread.RunJobs();
        Assert.That(confirm.IsVisible, Is.True);
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(handler.Referrer, Is.Null);
        Assert.That(handler.CookieHeader, Is.Null);
        Assert.That(profile.Downloads.Single().Referrer, Is.Null);

        completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.OnNavigationCompleted(
            null,
            new WebViewNavigationCompletedEventArgs
            {
                Request = new Uri("https://files.example/page"),
                IsSuccess = true,
            }
        );
        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://files.example/media.mp3"}""",
            }
        );
        Dispatcher.UIThread.RunJobs();
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(handler.Referrer, Is.EqualTo(new Uri("https://files.example/")));
        Assert.That(handler.CookieHeader, Is.EqualTo("session=private"));
    }

    [AvaloniaTest]
    [TestCase("stopped")]
    [TestCase("failed-before-commit")]
    [TestCase("failed-after-commit")]
    [TestCase("uncommitted-stopped")]
    public async Task DownloadsAfterAbortedNavigationKeepCommittedPageMetadataWhenCommitsAreReported(string scenario)
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        bool hasCommittedInitial = scenario != "uncommitted-stopped";
        var initial = hasCommittedInitial ? new Uri("https://original.example/page") : WebBrowserTabViewModel.BlankPage;
        var next =
            scenario == "failed-after-commit"
                ? new Uri("https://partial.example/page")
                : new Uri("https://hang.example/");
        Uri media =
            scenario == "failed-after-commit"
                ? new Uri("https://partial.example/media.mp3")
                : new Uri("https://original.example/media.mp3");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), initial, profile);
        using var view = CreateView(vm, includesSubframes: true, reportsNavigationCommits: true);
        if (hasCommittedInitial)
            view.OnNativeNavigationCommitted(initial);
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        view.DownloadCookiesProvider = (_, _) =>
            Task.FromResult<IReadOnlyList<Cookie>>([
                new("session", "private", "/", "original.example") { Secure = true },
                new("session", "private", "/", "partial.example") { Secure = true },
            ]);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();

        vm.Address.Value = next.AbsoluteUri;
        view.NavigateFromAddress();
        if (scenario == "failed-after-commit")
        {
            view.OnNativeNavigationCommitted(next);
        }
        if (scenario is "stopped" or "uncommitted-stopped")
        {
            vm.PrepareNavigationStop();
            view.OnNavigationStopped();
        }
        else
        {
            view.OnNavigationCompleted(
                null,
                new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = false }
            );
        }

        Assert.That(vm.IsLoading.Value, Is.False);
        Assert.That(vm.CurrentUri, Is.EqualTo(next));

        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = $$"""{"kind":"beutl-download","url":"{{media.AbsoluteUri}}","referrerPolicy":"origin"}""",
            }
        );
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.True);
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Uri? expectedDocument = scenario switch
        {
            "uncommitted-stopped" => null,
            "failed-after-commit" => next,
            _ => initial,
        };
        Uri? expectedReferrer =
            expectedDocument == null ? null : new Uri(expectedDocument.GetLeftPart(UriPartial.Authority) + "/");
        Assert.Multiple(() =>
        {
            Assert.That(handler.Referrer, Is.EqualTo(expectedReferrer));
            Assert.That(handler.CookieHeader, Is.EqualTo(expectedDocument == null ? null : "session=private"));
            Assert.That(profile.Downloads.Single().Referrer, Is.EqualTo(expectedReferrer));
        });
    }

    [AvaloniaTest]
    public async Task TypedNativeDownloadKeepsUnknownPageMetadataForHistoryRetries()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var page = new Uri("https://original.example/page");
        var download = new Uri("https://files.example/download");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page, profile);
        using var view = CreateView(vm, includesSubframes: true, reportsNavigationCommits: true);
        view.OnNativeNavigationCommitted(page);
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        view.DownloadCookiesProvider = (_, _) =>
            Task.FromResult<IReadOnlyList<Cookie>>([new("session", "private", "/", "files.example") { Secure = true }]);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        var window = new Window { Content = view };
        try
        {
            window.Show();
            vm.Address.Value = download.AbsoluteUri;
            view.NavigateFromAddress();
            view.OnNativeDownloadRequested(download, "file.mp3", new ResponseDownloadSource("file.mp3"));
            Dispatcher.UIThread.RunJobs();
            view.FindControl<Button>("ConfirmPageDownloadButton")!
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(profile.Downloads.Single().Referrer, Is.Null);

            completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var menu = (FAMenuFlyout)view.FindControl<Button>("BrowserMenuButton")!.Flyout!;
            menu.Items.OfType<FAMenuFlyoutItem>()
                .Single(item => item.Text == Beutl.Language.Strings.BrowserDownloads)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            view.FindControl<ContentControl>("ToolPanelContent")!
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), Beutl.Language.Strings.BrowserRetry))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(handler.CookieHeader, Is.EqualTo("session=private"));
            Assert.That(handler.Referrer, Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task PreservedNativeDownloadKeepsItsUnknownPageMetadata()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var page = new Uri("https://original.example/page");
        var next = new Uri("https://next.example/page");
        var download = new Uri("https://files.example/download");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page, profile);
        using var view = CreateView(vm, includesSubframes: false);
        view.OnNativeNavigationCommitted(page);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        vm.Address.Value = download.AbsoluteUri;
        view.NavigateFromAddress();
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = download });
        view.OnWindowsNativeDownloadRequested(download, "file.mp3", new ResponseDownloadSource("file.mp3"));
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);

        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = true });
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.True);
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(profile.Downloads.Single().Referrer, Is.Null);
    }

    [AvaloniaTest]
    public void AmbiguousNavigationInvalidatesAnOfferWithoutReenablingDismissedRequests()
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://page.example/")
        );
        using var view = CreateView(vm, includesSubframes: true);
        void Request()
        {
            view.OnWebMessageReceived(
                null,
                new WebMessageReceivedEventArgs
                {
                    Body = """{"kind":"beutl-download","url":"https://files.example/movie.mp4"}""",
                }
            );
            Dispatcher.UIThread.RunJobs();
        }
        Request();
        view.OnNavigationStarted(
            null,
            new WebViewNavigationStartingEventArgs { Request = new Uri("https://other.example/") }
        );
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.False);
        Request();
        view.FindControl<Button>("DismissDownloadStatusButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        view.OnNavigationStarted(
            null,
            new WebViewNavigationStartingEventArgs { Request = new Uri("https://frame.example/") }
        );
        Request();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.False);
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void PageDownloadRequestsExpireWithTheirDocumentOrContext(bool clearContext, bool queued)
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://page.example/")
        );
        using var view = CreateView(vm, getPageTitle: _ => Task.FromResult<string?>("Page"));
        view.PageScriptRunner = _ => Task.FromResult<string?>("true");
        int optionsOpened = 0;
        view.DownloadOptionsSelector = (_, _) =>
        {
            optionsOpened++;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://files.example/movie.mp4"}""",
            }
        );
        if (!queued)
            Dispatcher.UIThread.RunJobs();
        if (clearContext)
            view.DataContext = null;
        else
            view.OnNavigationCompleted(
                null,
                new WebViewNavigationCompletedEventArgs { Request = new Uri("https://next.example/"), IsSuccess = true }
            );
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.False);
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.That(optionsOpened, Is.Zero);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void PageMediaNavigationsAndPopupsAlsoRequireNativeConfirmation(bool popup)
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://page.example/")
        );
        using var view = CreateView(vm, includesSubframes: false);
        int optionsOpened = 0;
        view.DownloadOptionsSelector = (_, _) =>
        {
            optionsOpened++;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        var media = new Uri("https://files.example/movie.mp4");
        if (popup)
        {
            var request = new WebViewNewWindowRequestedEventArgs { Request = media };
            view.OnNewWindowRequested(null, request);
            Assert.That(request.Handled, Is.True);
        }
        else
        {
            var request = new WebViewNavigationStartingEventArgs { Request = media };
            view.OnNavigationStarted(null, request);
            Assert.That(request.Cancel, Is.True);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.That(optionsOpened, Is.Zero);
        view.FindControl<Button>("ConfirmPageDownloadButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.That(optionsOpened, Is.EqualTo(1));
    }

    [AvaloniaTest]
    [TestCase(320)]
    [TestCase(640)]
    public void PageDownloadNotificationStaysCompactAndKeepsThePageVisible(int width)
    {
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            new Uri("https://page.example/")
        );
        using var view = CreateView(vm);
        var window = new Window
        {
            Width = width,
            Height = 520,
            Content = view,
        };
        try
        {
            window.Show();
            view.OnWebMessageReceived(
                null,
                new WebMessageReceivedEventArgs
                {
                    Body = new JsonObject
                    {
                        ["kind"] = "beutl-download",
                        ["url"] = "https://files.example/" + new string('a', 500) + ".mp4",
                    }.ToJsonString(),
                }
            );
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var status = view.FindControl<Grid>("DownloadStatusPanel")!;
            var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
            Assert.That(view.FindControl<Grid>("BrowserSurface")!.IsVisible, Is.True);
            Assert.That(status.Bounds.Height, Is.InRange(1, 110));
            var position = confirm.TranslatePoint(default, status)!.Value;
            Assert.That(position.X, Is.GreaterThanOrEqualTo(0));
            Assert.That(position.X + confirm.Bounds.Width, Is.LessThanOrEqualTo(status.Bounds.Width));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("about:blank", false)]
    [TestCase("about:blank", true)]
    [TestCase("https://page.example/current", false)]
    [TestCase("https://page.example/current", true)]
    [TestCase("about:blank", false, true)]
    [TestCase("about:blank", true, true)]
    [TestCase("https://page.example/current", false, true)]
    [TestCase("https://page.example/current", true, true)]
    public async Task TypedMediaDownloadsKeepTheNavigationState(
        string initialAddress,
        bool confirm,
        bool navigationPending = false
    )
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var initialUri = new Uri(initialAddress);
        var mediaUri = new Uri("https://downloads.example/clip.mp4");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), initialUri, profile);
        var native = new NativeWebView { Source = initialUri };
        using var view = new WebBrowserTabView(_ => native, () => (true, null, false))
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };
        using var client = new HttpClient(new MediaHandler());
        view.MediaDownloader = new BrowserMediaDownload(client);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        Uri? requested = null;
        view.DownloadOptionsSelector = (uri, _) =>
        {
            requested = uri;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(confirm ? new(root, false) : null);
        };
        vm.CompleteNavigation(initialUri, true, false, false);
        Uri currentUri = navigationPending ? new Uri("https://pending.example/page") : initialUri;
        if (navigationPending)
            vm.BeginNavigation(currentUri);
        string header = vm.Header.Value;
        vm.Address.Value = mediaUri.AbsoluteUri;
        view.NavigateFromAddress();
        if (confirm)
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(requested, Is.EqualTo(mediaUri));
        Assert.That(vm.Address.Value, Is.EqualTo(WebBrowserTabViewModel.FormatAddress(currentUri)));
        Assert.That(vm.CurrentUri, Is.EqualTo(currentUri));
        Assert.That(native.Source, Is.EqualTo(initialUri));
        Assert.That(vm.Header.Value, Is.EqualTo(header));
        Assert.That(vm.HasWebAddress.Value, Is.EqualTo(currentUri != WebBrowserTabViewModel.BlankPage));
        Assert.That(vm.IsLoading.Value, Is.EqualTo(navigationPending));
        if (navigationPending)
        {
            view.OnNavigationCompleted(
                null,
                new WebViewNavigationCompletedEventArgs { Request = currentUri, IsSuccess = false }
            );
            Assert.That(vm.IsLoading.Value, Is.False);
            Assert.That(vm.ErrorMessage.Value, Is.Not.Empty);
            Assert.That(vm.CurrentUri, Is.EqualTo(currentUri));
            Assert.That(vm.AddressSuggestions, Does.Not.Contain(currentUri.AbsoluteUri));
        }
        var saved = new JsonObject();
        vm.WriteToJson(saved);
        Assert.That(saved["source"]!.GetValue<string>(), Is.EqualTo(vm.Address.Value));
    }

    [AvaloniaTest]
    public void UnsavedScene_DisablesProjectDestinationAndTimelineImport()
    {
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()));
        Assert.That(vm.ProjectDownloadDirectory, Is.Null);
        Assert.That(vm.CanAddDownloadedMedia, Is.False);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task RestoredMediaTabsKeepBlankStateWhenTheDownloadIsCanceledOrCompleted(bool confirm)
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var media = new Uri("https://files.example/restored.mp4");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(new Scene()),
            WebBrowserTabViewModel.BlankPage,
            profile
        );
        vm.ReadFromJson(new JsonObject { ["source"] = media.AbsoluteUri });
        var native = new NativeWebView();
        using var view = new WebBrowserTabView(
            uri =>
            {
                native.Source = uri;
                return native;
            },
            () => (true, null, false)
        )
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        using var client = new HttpClient(new MediaHandler());
        view.MediaDownloader = new BrowserMediaDownload(client);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        Uri? requested = null;
        view.DownloadOptionsSelector = (uri, _) =>
        {
            requested = uri;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(confirm ? new(root, false) : null);
        };
        view.DataContext = vm;
        Dispatcher.UIThread.RunJobs();
        if (confirm)
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(requested, Is.EqualTo(media));
        Assert.That(native.Source, Is.EqualTo(WebBrowserTabViewModel.BlankPage));
        Assert.That(vm.CurrentUri, Is.EqualTo(native.Source));
        Assert.That(vm.Address.Value, Is.Empty);
        Assert.That(vm.HasWebAddress.Value, Is.False);
        Assert.That(vm.IsLoading.Value, Is.False);
        Assert.That(vm.Header.Value, Does.Not.Contain(media.Host));
        var saved = new JsonObject();
        vm.WriteToJson(saved);
        Assert.That(saved["source"]!.GetValue<string>(), Is.Empty);
    }

    // GitHub's "Download raw file" fetches the file into a blob: URL and clicks a download link to it.
    [AvaloniaTest]
    public async Task GeneratedFileOfferNamesTheFileAndRecordsItsPage()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var page = new Uri("https://github.com/b-editor/beutl/blob/main/README.md");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        var project = new Project { Uri = new Uri(Path.Combine(root, "project.bep")) };
        var scene = new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) };
        project.Items.Add(scene);
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(scene), page, profile);
        using var view = CreateView(vm, includesSubframes: true);
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = page, IsSuccess = true });
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        const string readme = "<p align=\"center\">\n  <img src=\"logo.png\">\n</p>\n\n# Beutl\n";
        var source = new GeneratedDownloadSource("README.md", readme);
        var window = new Window
        {
            Width = 320,
            Height = 600,
            Content = view,
        };
        try
        {
            window.Show();
            view.OnGeneratedDownloadRequested(new Uri("https://github.com/"), "README.md", source);
            Dispatcher.UIThread.RunJobs();
            var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(confirm.IsVisible, Is.True);
                Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo("README.md"));
                Assert.That(vm.CurrentUri, Is.EqualTo(page));
                Assert.That(vm.IsLoading.Value, Is.False);
            });
            confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var options = (BrowserDownloadOptionsView)
                view.FindControl<ContentControl>("DownloadOptionsContent")!.Content!;
            Assert.That(options.FileName, Is.EqualTo("README.md"));
            Assert.That(options.SourceHost, Is.EqualTo("github.com"));
            options
                .FindControl<Button>("ConfirmDownloadButton")!
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            BrowserDownloadRecord record = profile.Downloads.Single();
            Assert.Multiple(() =>
            {
                Assert.That(Path.GetFileName(record.FilePath), Is.EqualTo("README.md"));
                Assert.That(File.ReadAllText(record.FilePath), Is.EqualTo(readme));
                // Its blob: address cannot be requested again, so the history keeps the page that made it.
                Assert.That(record.Url, Is.EqualTo(page.AbsoluteUri));
                Assert.That(record.Generated, Is.True);
                Assert.That(source.IsDisposed, Is.True);
                Assert.That(vm.CurrentUri, Is.EqualTo(page));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void GeneratedFileLeavesALoadingPageAloneAndWaitsForIt()
    {
        var page = new Uri("https://github.com/b-editor/beutl/blob/main/README.md");
        var next = new Uri("https://next.example/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: true);
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = page, IsSuccess = true });
        Uri? offered = null;
        view.DownloadOptionsSelector = (uri, _) =>
        {
            offered = uri;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        vm.Address.Value = next.AbsoluteUri;
        view.NavigateFromAddress();
        var source = new GeneratedDownloadSource("notes.txt", "notes");

        // The page still on display made the file while the next one loads. A data: URL names no creator.
        view.OnGeneratedDownloadRequested(null, "notes.txt", source);
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.Multiple(() =>
        {
            Assert.That(vm.IsLoading.Value, Is.True);
            Assert.That(vm.CurrentUri, Is.EqualTo(next));
            Assert.That(confirm.IsVisible, Is.False);
            Assert.That(source.IsDisposed, Is.False);
        });

        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = true });
        Dispatcher.UIThread.RunJobs();
        Assert.That(confirm.IsVisible, Is.True);
        Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo("notes.txt"));
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.That(offered, Is.EqualTo(page));
        Assert.That(source.IsDisposed, Is.True);
    }

    // WebView2 reports a page only once it has loaded, so its handler names the document the script ran in.
    [AvaloniaTest]
    public void AGeneratedFileFromAPageStillLoadingIsCreditedToThatPage()
    {
        var page = new Uri("https://page.example/");
        var next = new Uri("https://next.example/report");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: false);
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = page, IsSuccess = true });
        Uri? offered = null;
        view.DownloadOptionsSelector = (uri, _) =>
        {
            offered = uri;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });

        // The next page committed and generated the file while its images were still loading.
        view.OnGeneratedDownloadRequested(null, "report.csv", new GeneratedDownloadSource("report.csv", "a,b"), next);
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = true });
        Dispatcher.UIThread.RunJobs();
        view.FindControl<Button>("ConfirmPageDownloadButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.That(offered, Is.EqualTo(next));
    }

    // WKWebView reports a page once it has loaded, after a script on it could already generate a file.
    [AvaloniaTest]
    public void AGeneratedFileOfferOutlivesTheLoadOfThePageThatMadeIt()
    {
        var page = new Uri("https://page.example/");
        var next = new Uri("https://page.example/report");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page);
        using var view = CreateView(vm, includesSubframes: true);
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = page, IsSuccess = true });
        Uri? offered = null;
        view.DownloadOptionsSelector = (uri, _) =>
        {
            offered = uri;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };

        // A link starts the next page, which commits and generates a file while its images still load.
        view.OnNativeNavigationStarted();
        view.OnNativeNavigationCommitted(next);
        var source = new GeneratedDownloadSource("report.csv", "a,b");
        view.OnGeneratedDownloadRequested(page, "report.csv", source);
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(confirm.IsVisible, Is.True);

        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = true });
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(source.IsDisposed, Is.False);
            Assert.That(confirm.IsVisible, Is.True);
        });
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.That(offered, Is.EqualTo(next));
    }

    // An embedded document from another origin, such as an ad, cannot pass its file off as the page's. The same host
    // over another scheme or port is another origin too.
    [AvaloniaTest]
    [TestCase("https://ads.example/")]
    [TestCase("http://github.com/")]
    [TestCase("https://github.com:8443/")]
    public async Task AGeneratedFileFromAnotherSiteIsCreditedToThatSite(string creator)
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var page = new Uri("https://github.com/b-editor/beutl/blob/main/README.md");
        var embedded = new Uri(creator);
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(new Scene()), page, profile);
        using var view = CreateView(vm, includesSubframes: true);
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = page, IsSuccess = true });
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        Uri? offered = null;
        view.DownloadOptionsSelector = (uri, _) =>
        {
            offered = uri;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        };

        view.OnGeneratedDownloadRequested(embedded, "invoice.pdf", new GeneratedDownloadSource("invoice.pdf", "%PDF"));
        Dispatcher.UIThread.RunJobs();
        var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
        Assert.That(
            ToolTip.GetTip(view.FindControl<TextBlock>("DownloadStatusText")!),
            Is.EqualTo(embedded.AbsoluteUri)
        );
        confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(offered, Is.EqualTo(embedded));
            Assert.That(profile.Downloads.Single().Url, Is.EqualTo(embedded.AbsoluteUri));
            Assert.That(vm.CurrentUri, Is.EqualTo(page));
        });
    }

    private sealed class GeneratedDownloadSource(string name, string content) : IBrowserDownloadSource
    {
        internal bool IsDisposed { get; private set; }

        public bool IsGenerated => true;

        public Task<string> SaveAsync(
            string directory,
            IProgress<(long Received, long? Total)>? progress,
            CancellationToken cancellationToken
        )
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            string staged = Path.Combine(directory, ".staging", "response");
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            File.WriteAllText(staged, content);
            return Task.FromResult(
                BrowserMediaDownload.PublishGeneratedFile(staged, directory, name, cancellationToken)
            );
        }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class ResponseDownloadSource(string name, string? method = null) : IBrowserDownloadSource
    {
        internal bool IsDisposed { get; private set; }
        internal int Saves { get; private set; }

        public string? RequestMethod => method;

        public async Task<string> SaveAsync(
            string directory,
            IProgress<(long Received, long? Total)>? progress,
            CancellationToken cancellationToken
        )
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            Saves++;
            await using var input = new MemoryStream([1, 2, 3]);
            return await BrowserMediaDownload.SaveAsync(
                input,
                directory,
                name,
                progress,
                cancellationToken,
                input.Length
            );
        }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class ExpiredDownloadHandler : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Gone) { RequestMessage = request });
        }
    }

    private sealed class MediaHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var content = new ByteArrayContent([1, 2, 3]);
            content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request }
            );
        }
    }

    private sealed class ReferrerHandler : HttpMessageHandler
    {
        internal Uri? Referrer { get; private set; }
        internal string? CookieHeader { get; private set; }
        internal string? UserAgent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Referrer = request.Headers.Referrer;
            CookieHeader = request.Headers.TryGetValues("Cookie", out var cookies) ? string.Join("; ", cookies) : null;
            UserAgent = request.Headers.TryGetValues("User-Agent", out var userAgents)
                ? string.Join(" ", userAgents)
                : null;
            var content = new ByteArrayContent([1, 2, 3]);
            content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request }
            );
        }
    }

    private sealed class DownloadTestDecoder : IDecoderInfo
    {
        public string Name => "Browser download tests";

        public IEnumerable<string> VideoExtensions() => [".mp4"];

        public IEnumerable<string> AudioExtensions() => [".mp3"];

        public MediaReader? Open(string file, MediaOptions options) => null;
    }

    private sealed class ArchiveHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            // An empty ZIP archive: only its end-of-central-directory record.
            var content = new ByteArrayContent([0x50, 0x4B, 0x05, 0x06, .. new byte[18]]);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content }
            );
        }
    }

    private sealed class SvgHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var content = new StringContent("<svg xmlns='http://www.w3.org/2000/svg'/>");
            content.Headers.ContentType = new MediaTypeHeaderValue("image/svg+xml");
            content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
            {
                FileName = "image.svg",
            };
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content }
            );
        }
    }
}
