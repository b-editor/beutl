using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Xaml.Interactivity;
using Beutl.Controls;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Moq;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class BrowserToolPanelsTests
{
    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(640, false)]
    [TestCase(320, true)]
    [TestCase(640, true)]
    public void Address_input_matches_buttons_and_keeps_focus_and_text_entry(int width, bool light)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var uri = new Uri("https://example.com/long/path?q=value");
        using var vm = new WebBrowserTabViewModel(
            CreateContext(root),
            uri,
            new BrowserProfile(Path.Combine(root, "profile.json"))
        );
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.DataContext = vm;
        vm.CompleteNavigation(uri, true, false, false);
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = 400,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            WebBrowserAddressBox address = view.FindControl<WebBrowserAddressBox>("AddressTextBox")!;
            Button menu = view.FindControl<Button>("BrowserMenuButton")!;
            address.SuggestionsEnabled = false;
            menu.Focus();
            HeadlessTestHelpers.Render();
            Border border = address.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement");
            Assert.That(address.Theme, Is.SameAs(view.FindResource("LayerHeaderNameTextBoxTheme")));
            Assert.That(border.BorderThickness, Is.EqualTo(default(Thickness)));
            Assert.That(((ISolidColorBrush)border.Background!).Color.A, Is.Zero);
            CheckHeight();
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"address-idle-{width}-{light}");

            window.MouseMove(
                address.TranslatePoint(new Point(address.Bounds.Width / 2, address.Bounds.Height / 2), window)!.Value
            );
            HeadlessTestHelpers.Render();
            CheckHeight();
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"address-hover-{width}-{light}");

            address.Focus(NavigationMethod.Tab);
            HeadlessTestHelpers.Render();
            CheckHeight();
            Assert.That(address.SelectedText, Is.EqualTo(uri.AbsoluteUri));
            Assert.That(address.BorderThickness, Is.EqualTo(default(Thickness)));
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"address-focused-{width}-{light}");
            window.KeyTextInput("検索テスト");
            Assert.That(address.Address, Is.EqualTo("検索テスト"));
            menu.Focus();
            HeadlessTestHelpers.Render();
            Assert.That(address.Text, Is.EqualTo("検索テスト"));
            CheckHeight();

            void CheckHeight()
            {
                Assert.That(address.Bounds.Height, Is.EqualTo(menu.Bounds.Height));
                Assert.That(
                    address.TranslatePoint(default, view)!.Value.Y,
                    Is.EqualTo(menu.TranslatePoint(default, view)!.Value.Y)
                );
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(320)]
    [TestCase(640)]
    public async Task PanelsRemainReadableAndDownloadActionsStayVisible(int width)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, "森林の木漏れ日.mp4");
        File.WriteAllText(file, "media");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        profile.AddDownload(new Uri("https://photos.example.com/reference.png"), Path.Combine(root, "reference.png"));
        profile.AddDownload(new Uri("https://videos.example.com/forest.mp4"), file);
        var uri = new Uri("https://example.com/");
        using var vm = new WebBrowserTabViewModel(CreateContext(root), uri, profile);
        using var view = new WebBrowserTabView(url => new NativeWebView { Source = url }, () => (true, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.DataContext = vm;
        vm.CompleteNavigation(uri, true, false, false);
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = 640,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            OpenMenu(view, Strings.BrowserDownloads);
            Dispatcher.UIThread.RunJobs();
            AssertFits(view);
            var header = view.FindControl<ToolTabBar>("ToolPanelHeader")!;
            var addressBar = view.FindControl<ToolTabBar>("AddressBar")!;
            var close = view.FindControl<Button>("CloseBrowserPanelButton")!;
            var menu = view.FindControl<Button>("BrowserMenuButton")!;
            double closeRight = close.TranslatePoint(default, header)!.Value.X + close.Bounds.Width;
            double menuRight = menu.TranslatePoint(default, addressBar)!.Value.X + menu.Bounds.Width;
            Assert.Multiple(() =>
            {
                Assert.That(
                    header.Bounds.Height,
                    Is.EqualTo(addressBar.Bounds.Height),
                    "the panel header should match the address bar height"
                );
                Assert.That(
                    header.Bounds.Width - closeRight,
                    Is.EqualTo(addressBar.Bounds.Width - menuRight),
                    "the panel close button should have the same right inset as the address bar menu"
                );
                Assert.That(
                    close.Bounds.Size,
                    Is.EqualTo(menu.Bounds.Size),
                    "the two bars should use the same icon button size"
                );
            });
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"history-{width}");
            profile.ClearHistory();
            Dispatcher.UIThread.RunJobs();
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"history-empty-{width}");

            Task<WebBrowserTabView.BrowserDownloadOptions?> pending = view.ChooseDownloadOptionsAsync(
                new Uri("https://videos.example.com/forest-light.mp4?download=true"),
                default
            );
            Dispatcher.UIThread.RunJobs();
            AssertFits(view);
            var options = (BrowserDownloadOptionsView)
                view.FindControl<ContentControl>("DownloadOptionsContent")!.Content!;
            var confirm = options.FindControl<Button>("ConfirmDownloadButton")!;
            Assert.That(ToolTip.GetTip(confirm), Is.EqualTo(Strings.BrowserDownloadDragHint));
            // The dialog fades and grows in like the command palette, then settles at rest.
            var card = view.FindControl<Border>("DownloadOptionsCard")!;
            Assert.Multiple(() =>
            {
                Assert.That(card.Opacity, Is.EqualTo(0));
                Assert.That(card.RenderTransform, Is.TypeOf<ScaleTransform>());
            });
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return card.Opacity == 1 && card.RenderTransform is null;
                },
                message: "The download options did not settle open."
            );
            Point confirmPosition = confirm.TranslatePoint(default, window)!.Value;
            Assert.That(confirmPosition.Y + confirm.Bounds.Height, Is.LessThanOrEqualTo(window.Bounds.Height));
            // The options are a popup under the address bar: on this tall tab their card takes the height of
            // its content, so the download button is not pinned to the bottom of the window.
            Assert.Multiple(() =>
            {
                Assert.That(view.FindControl<Popup>("DownloadOptionsPopup")!.IsOpen, Is.True);
                Assert.That(card.Bounds.Height, Is.LessThan(window.Bounds.Height - addressBar.Bounds.Height));
                Assert.That(
                    confirmPosition.Y + confirm.Bounds.Height,
                    Is.LessThan(window.Bounds.Height - addressBar.Bounds.Height)
                );
                // The popup width is capped (600px, minus the card's side margins) and centered under
                // the address bar, however wide the tab is.
                Assert.That(card.Bounds.Width, Is.LessThanOrEqualTo(600 - 16));
                double cardCenterX = card.TranslatePoint(default, view)!.Value.X + card.Bounds.Width / 2;
                Assert.That(cardCenterX, Is.EqualTo(view.Bounds.Width / 2).Within(2));
            });
            Assert.That(options.SelectedDirectory, Is.EqualTo(Path.Combine(root, "resources", "downloads")));
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"download-options-{width}");
            window.Height = 360;
            window.UpdateLayout();
            confirmPosition = confirm.TranslatePoint(default, window)!.Value;
            Assert.That(confirmPosition.Y + confirm.Bounds.Height, Is.LessThanOrEqualTo(window.Bounds.Height));
            Assert.That(confirmPosition.Y, Is.GreaterThan(0));
            view.CloseBrowserPanel();
            Assert.That(await pending, Is.Null);

            window.Height = 220;
            view.PageScriptRunner = _ => Task.FromResult<string?>("{\"Index\":2,\"Count\":24}");
            OpenMenu(view, Strings.BrowserFindMenu);
            view.FindControl<TextBox>("FindTextBox")!.Text = "forest";
            Dispatcher.UIThread.RunJobs();
            await view.FindInPageAsync(0);
            window.UpdateLayout();
            AssertFits(view);
            // The banner popup is width-capped and centered like the download dialog.
            var bannerScroll = view.FindControl<ScrollViewer>("BannerScroll")!;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return bannerScroll.Opacity == 1 && bannerScroll.RenderTransform is null;
                },
                message: "The find banner did not settle open."
            );
            var findPanel = view.FindControl<Border>("FindPanel")!;
            double findCenterX = findPanel.TranslatePoint(default, view)!.Value.X + findPanel.Bounds.Width / 2;
            Assert.That(findCenterX, Is.EqualTo(view.Bounds.Width / 2).Within(2));
            Assert.That(view.FindControl<Button>("FindNextButton")!.IsEnabled, Is.True);
            Assert.That(view.FindControl<TextBox>("FindTextBox")!.Bounds.Width, Is.GreaterThan(140));
            Assert.That(view.FindControl<TextBlock>("FindStatusText")!.IsVisible, Is.False);
            Assert.That(view.FindControl<TextBlock>("FindCountText")!.IsEffectivelyVisible, Is.True);
            Assert.That(
                view.FindControl<TextBlock>("FindCountText")!.Text,
                Is.EqualTo(string.Format(Strings.BrowserFindCount, 2, 24))
            );
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"find-{width}");
            view.PageScriptRunner = _ => Task.FromResult<string?>("{\"Index\":0,\"Count\":0}");
            await view.FindInPageAsync(0);
            Assert.That(view.FindControl<Button>("FindNextButton")!.IsEnabled, Is.False);
            Assert.That(view.FindControl<TextBlock>("FindStatusText")!.Text, Is.EqualTo(Strings.BrowserFindNoResults));
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"find-no-results-{width}");
            view.PageScriptRunner = _ => Task.FromResult<string?>(null);
            await view.FindInPageAsync(0);
            Assert.That(view.FindControl<TextBlock>("FindCountText")!.Text, Is.Empty);
            Assert.That(
                view.FindControl<TextBlock>("FindStatusText")!.Text,
                Is.EqualTo(Strings.BrowserFindUnavailable)
            );
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"find-unavailable-{width}");
        }
        finally
        {
            window.Close();
            Directory.Delete(root, true);
        }
    }

    [AvaloniaTest]
    [TestCase(320)]
    [TestCase(640)]
    public void LongPanelTitlesWrapWithoutClippingOrHidingTheCloseButton(int width)
    {
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = 360,
        };
        bool closed = false;
        try
        {
            // A fixed title stays long enough to wrap whichever language and wording the UI uses.
            string title = string.Join(" ", Enumerable.Repeat("Download the requested file", 6));
            view.ShowBrowserPanel(title, new TextBlock { Text = "Content" }, () => closed = true);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            AssertFits(view);

            var header = view.FindControl<ToolTabBar>("ToolPanelHeader")!;
            var addressBar = view.FindControl<ToolTabBar>("AddressBar")!;
            var titleText = view.FindControl<TextBlock>("ToolPanelTitle")!;
            var close = view.FindControl<Button>("CloseBrowserPanelButton")!;
            Point titlePosition = titleText.TranslatePoint(default, header)!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(header.Bounds.Height, Is.GreaterThan(addressBar.Bounds.Height));
                Assert.That(titlePosition.Y, Is.GreaterThanOrEqualTo(0));
                Assert.That(titlePosition.Y + titleText.Bounds.Height, Is.LessThanOrEqualTo(header.Bounds.Height));
                Assert.That(close.IsEffectivelyVisible, Is.True);
            });

            close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(closed, Is.True);
            Assert.That(view.FindControl<Grid>("ToolPanel")!.IsVisible, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("navigation", true)]
    [TestCase("zoom", true)]
    [TestCase("same zoom", true)]
    [TestCase("same zoom", false)]
    [TestCase("current", true)]
    [TestCase("current", false)]
    public async Task ZoomFailuresOnlyAffectThePageAndZoomThatRequestedThem(string supersededBy, bool throws)
    {
        using var vm = new WebBrowserTabViewModel(
            TestShell.CreateEditorContextMock().Object,
            new Uri("https://original.example/")
        );
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            getPageTitle: _ => Task.FromResult<string?>("Page")
        )
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };
        var pending = new TaskCompletionSource<string?>();
        view.PageScriptRunner = _ => pending.Task;
        Task zoom = view.SetPageZoomAsync(110);
        view.PageScriptRunner = _ => Task.FromResult<string?>("true");
        if (supersededBy == "navigation")
            view.OnNavigationCompleted(
                null,
                new WebViewNavigationCompletedEventArgs { Request = new Uri("https://next.example/"), IsSuccess = true }
            );
        else if (supersededBy == "zoom")
            await view.SetPageZoomAsync(120);
        else if (supersededBy == "same zoom")
            await view.SetPageZoomAsync(110);

        view.OnWebMessageReceived(
            null,
            new WebMessageReceivedEventArgs
            {
                Body = """{"kind":"beutl-download","url":"https://files.example/movie.mp4"}""",
            }
        );
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        if (throws)
            pending.SetException(new InvalidOperationException("The previous script context was destroyed."));
        else
            pending.SetResult("false");
        await zoom;
        bool current = supersededBy == "current";
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.EqualTo(!current));
        Assert.That(
            view.FindControl<TextBlock>("DownloadStatusText")!.Text,
            Is.EqualTo(current ? Strings.BrowserPageToolsUnavailable : Strings.BrowserPageDownloadRequest)
        );
    }

    [AvaloniaTest]
    public async Task FindFeedbackIndicatesWhenTheMatchLimitIsReached()
    {
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.FindControl<Border>("FindPanel")!.IsVisible = true;
        view.FindControl<TextBox>("FindTextBox")!.Text = "a";
        view.PageScriptRunner = _ => Task.FromResult<string?>("{\"Index\":1,\"Count\":1000,\"LimitReached\":true}");
        await view.FindInPageAsync(0);
        Assert.That(
            view.FindControl<TextBlock>("FindCountText")!.Text,
            Is.EqualTo(string.Format(Strings.BrowserFindCount, 1, "1000+"))
        );
        Assert.That(view.FindControl<Button>("FindNextButton")!.IsEnabled, Is.True);
    }

    [AvaloniaTest]
    public async Task FindFeedbackIgnoresResultsFromAnOlderRequest()
    {
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.FindControl<Border>("FindPanel")!.IsVisible = true;
        var first = new TaskCompletionSource<string?>();
        var second = new TaskCompletionSource<string?>();
        view.PageScriptRunner = _ => first.Task;
        view.FindControl<TextBox>("FindTextBox")!.Text = "first";
        Task oldRequest = view.FindInPageAsync(0);
        view.PageScriptRunner = _ => second.Task;
        view.FindControl<TextBox>("FindTextBox")!.Text = "second";
        Task newRequest = view.FindInPageAsync(0);
        second.SetResult("{\"Index\":2,\"Count\":3}");
        await newRequest;
        first.SetResult("{\"Index\":0,\"Count\":0}");
        await oldRequest;
        Assert.That(
            view.FindControl<TextBlock>("FindCountText")!.Text,
            Is.EqualTo(string.Format(Strings.BrowserFindCount, 2, 3))
        );
        Assert.That(view.FindControl<TextBlock>("FindStatusText")!.IsVisible, Is.False);
        Assert.That(view.FindControl<Button>("FindNextButton")!.IsEnabled, Is.True);
    }

    [AvaloniaTest]
    public void UnsavedProjectsDisableUnavailableChoicesAndOtherTabsKeepTheirSelection()
    {
        var first = new BrowserDownloadOptionsView(
            new Uri("https://example.com/media.mp4"),
            "/project-a",
            "/materials-a",
            true
        );
        var second = new BrowserDownloadOptionsView(
            new Uri("https://example.com/media.mp4"),
            "/project-b",
            "/materials-b",
            true
        );
        var unsaved = new BrowserDownloadOptionsView(
            new Uri("https://example.com/media.mp4"),
            null,
            "/materials",
            false
        );
        var window = new Window { Content = new StackPanel { Children = { first, second, unsaved } } };
        try
        {
            window.Show();
            second.FindControl<RadioButton>("MaterialsDestination")!.IsChecked = true;
            Assert.That(first.SelectedDirectory, Is.EqualTo("/project-a"));
            Assert.That(second.SelectedDirectory, Is.EqualTo("/materials-b"));
            Assert.That(unsaved.SelectedDirectory, Is.EqualTo("/materials"));
            Assert.That(unsaved.FindControl<RadioButton>("ProjectDestination")!.IsEnabled, Is.False);
            Assert.That(unsaved.FindControl<CheckBox>("AddToTimelineCheckBox")!.IsEnabled, Is.False);
            Assert.That(unsaved.AddToTimeline, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void CustomDestination_PicksFolderBeforeConfirmingAndDragRequiresIt()
    {
        // The remembered folder is process-wide: another test that picks one must not change this test's start.
        string? remembered = BrowserDownloadOptionsView.RememberedCustomDirectory;
        BrowserDownloadOptionsView.RememberedCustomDirectory = null;
        var options = new BrowserDownloadOptionsView(
            new Uri("https://example.com/media.mp4"),
            "/project",
            "/materials",
            true
        );
        var window = new Window
        {
            Content = options,
            Width = 480,
            Height = 640,
        };
        try
        {
            window.Show();
            bool confirmed = false;
            options.Confirmed += () => confirmed = true;
            var custom = options.FindControl<RadioButton>("CustomDestination")!;
            var browse = options.FindControl<Button>("BrowseCustomDestinationButton")!;
            var confirm = options.FindControl<Button>("ConfirmDownloadButton")!;
            var behavior = Interaction.GetBehaviors(confirm).OfType<BrowserDownloadDragBehavior>().Single();
            options.DragDataFactory = directory => new BrowserDownloadDragData(
                "media.mp4",
                "https://example.com/media.mp4",
                Task.FromResult<string?>(directory)
            );

            Assert.That(browse.IsEnabled, Is.False);
            custom.IsChecked = true;
            Assert.That(browse.IsEnabled, Is.True);
            Assert.That(options.SelectedDirectory, Is.Null);
            // No folder has been picked, so a drag cannot start a download to nowhere.
            Assert.That(behavior.CreateDragData!(), Is.Null);

            // Canceling the picker at confirm keeps the options open and confirms nothing.
            options.FolderPicker = () => Task.FromResult<string?>(null);
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(confirmed, Is.False);
            Assert.That(options.SelectedDirectory, Is.Null);

            // Browsing picks the folder, and the choice is then offered for the next download.
            options.FolderPicker = () => Task.FromResult<string?>("/custom-folder");
            browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(options.CustomDirectory, Is.EqualTo("/custom-folder"));
            Assert.That(options.SelectedDirectory, Is.EqualTo("/custom-folder"));
            Assert.That(
                options.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
                Does.Contain("/custom-folder")
            );
            Assert.That(behavior.CreateDragData!()?.File.Result, Is.EqualTo("/custom-folder"));

            var next = new BrowserDownloadOptionsView(
                new Uri("https://example.com/media.mp4"),
                "/project",
                "/materials",
                true
            );
            Assert.That(next.CustomDirectory, Is.EqualTo("/custom-folder"));
            Assert.That(next.SelectedDirectory, Is.EqualTo("/project"));

            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(confirmed, Is.True);
        }
        finally
        {
            window.Close();
            BrowserDownloadOptionsView.RememberedCustomDirectory = remembered;
        }
    }

    [AvaloniaTest]
    public void SupersededFolderPick_DoesNotReplaceNewerFolder()
    {
        string? remembered = BrowserDownloadOptionsView.RememberedCustomDirectory;
        BrowserDownloadOptionsView.RememberedCustomDirectory = null;
        var options = new BrowserDownloadOptionsView(
            new Uri("https://example.com/media.mp4"),
            "/project",
            "/materials",
            true
        );
        var window = new Window
        {
            Content = options,
            Width = 480,
            Height = 640,
        };
        try
        {
            window.Show();
            var browse = options.FindControl<Button>("BrowseCustomDestinationButton")!;
            var picks = new List<TaskCompletionSource<string?>>();
            options.FolderPicker = () =>
            {
                var pick = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                picks.Add(pick);
                return pick.Task;
            };

            browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(picks, Has.Count.EqualTo(2));

            picks[1].SetResult("/new-folder");
            Dispatcher.UIThread.RunJobs();
            Assert.That(options.CustomDirectory, Is.EqualTo("/new-folder"));

            // The earlier picker finishes last; its folder must not replace the newer pick.
            picks[0].SetResult("/old-folder");
            Dispatcher.UIThread.RunJobs();
            Assert.That(options.CustomDirectory, Is.EqualTo("/new-folder"));
            Assert.That(BrowserDownloadOptionsView.RememberedCustomDirectory, Is.EqualTo("/new-folder"));
        }
        finally
        {
            window.Close();
            BrowserDownloadOptionsView.RememberedCustomDirectory = remembered;
        }
    }

    [AvaloniaTest]
    public void CanceledConfirmPicker_DoesNotConfirmAfterBrowsePick()
    {
        string? remembered = BrowserDownloadOptionsView.RememberedCustomDirectory;
        BrowserDownloadOptionsView.RememberedCustomDirectory = null;
        var options = new BrowserDownloadOptionsView(
            new Uri("https://example.com/media.mp4"),
            "/project",
            "/materials",
            true
        );
        var window = new Window
        {
            Content = options,
            Width = 480,
            Height = 640,
        };
        try
        {
            window.Show();
            bool confirmed = false;
            options.Confirmed += () => confirmed = true;
            var browse = options.FindControl<Button>("BrowseCustomDestinationButton")!;
            var confirm = options.FindControl<Button>("ConfirmDownloadButton")!;
            var picks = new List<TaskCompletionSource<string?>>();
            options.FolderPicker = () =>
            {
                var pick = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                picks.Add(pick);
                return pick.Task;
            };

            // Confirm starts a picker, then Browse supersedes it with its own.
            options.FindControl<RadioButton>("CustomDestination")!.IsChecked = true;
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(picks, Has.Count.EqualTo(2));

            picks[1].SetResult("/b-folder");
            Dispatcher.UIThread.RunJobs();
            Assert.That(options.CustomDirectory, Is.EqualTo("/b-folder"));

            // Canceling the confirm picker's own request must not confirm with the Browse pick's folder.
            picks[0].SetResult(null);
            Dispatcher.UIThread.RunJobs();
            Assert.That(confirmed, Is.False);
            Assert.That(options.CustomDirectory, Is.EqualTo("/b-folder"));

            // With a folder now picked, confirming again needs no picker and confirms.
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(picks, Has.Count.EqualTo(2));
            Assert.That(confirmed, Is.True);
        }
        finally
        {
            window.Close();
            BrowserDownloadOptionsView.RememberedCustomDirectory = remembered;
        }
    }

    [AvaloniaTest]
    public void WindowFolderPicker_SelectsTheCustomDestination()
    {
        string? remembered = BrowserDownloadOptionsView.RememberedCustomDirectory;
        BrowserDownloadOptionsView.RememberedCustomDirectory = null;
        string picked = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(picked);
        var folder = new Mock<IStorageFolder>();
        folder.SetupGet(x => x.Path).Returns(new Uri(picked));
        var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
        storage
            .Setup(x => x.OpenFolderPickerAsync(It.IsAny<FolderPickerOpenOptions>()))
            .ReturnsAsync(new[] { folder.Object });
        var options = new BrowserDownloadOptionsView(
            new Uri("https://example.com/media.mp4"),
            "/project",
            "/materials",
            true
        );
        var window = new Window
        {
            Content = options,
            Width = 480,
            Height = 640,
        };
        TestStorageProviderFactory.SetProvider(window, storage.Object);
        try
        {
            window.Show();
            // No FolderPicker seam: Browse must go through the window's storage provider.
            options
                .FindControl<Button>("BrowseCustomDestinationButton")!
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Settle();

            Assert.That(options.CustomDirectory, Is.EqualTo(picked));
            Assert.That(options.SelectedDirectory, Is.EqualTo(picked));
            storage.Verify(
                x =>
                    x.OpenFolderPickerAsync(
                        It.Is<FolderPickerOpenOptions>(pickerOptions => !pickerOptions.AllowMultiple)
                    ),
                Times.Once
            );
        }
        finally
        {
            window.Close();
            BrowserDownloadOptionsView.RememberedCustomDirectory = remembered;
            Directory.Delete(picked);
        }
    }

    [AvaloniaTest]
    public void FolderPickerFailure_LeavesCustomDestinationUnpickedAndUnconfirmed()
    {
        string? remembered = BrowserDownloadOptionsView.RememberedCustomDirectory;
        BrowserDownloadOptionsView.RememberedCustomDirectory = null;
        var options = new BrowserDownloadOptionsView(
            new Uri("https://example.com/media.mp4"),
            "/project",
            "/materials",
            true
        );
        var window = new Window
        {
            Content = options,
            Width = 480,
            Height = 640,
        };
        try
        {
            window.Show();
            bool confirmed = false;
            options.Confirmed += () => confirmed = true;
            options.FolderPicker = () => Task.FromException<string?>(new InvalidOperationException("picker failed"));

            options
                .FindControl<Button>("BrowseCustomDestinationButton")!
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(options.CustomDirectory, Is.Null);
            Assert.That(options.SelectedDirectory, Is.Null);

            options.FindControl<Button>("ConfirmDownloadButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(confirmed, Is.False);
        }
        finally
        {
            window.Close();
            BrowserDownloadOptionsView.RememberedCustomDirectory = remembered;
        }
    }

    [AvaloniaTest]
    public async Task PendingDownloadsShowProgressAndCanBeCanceledThenDismissed()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var client = new HttpClient(new PendingMediaHandler());
        using var vm = new WebBrowserTabViewModel(
            CreateContext(root),
            new Uri("https://example.com/"),
            new BrowserProfile(Path.Combine(root, "profile.json"))
        );
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (true, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.DataContext = vm;
        vm.CompleteNavigation(vm.CurrentUri, true, false, false);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false));
        var window = new Window
        {
            Content = view,
            Width = 320,
            Height = 220,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            Rect pageBounds = view.FindControl<ContentControl>("WebViewHost")!.Bounds;
            Task pending = view.DownloadMediaAsync(new Uri("https://example.com/video.mp4"), null);
            // The progress banner floats over the page in a popup instead of resizing it.
            Assert.Multiple(() =>
            {
                Assert.That(view.FindControl<Popup>("BannerPopup")!.IsOpen, Is.True);
                Assert.That(view.FindControl<ContentControl>("WebViewHost")!.Bounds, Is.EqualTo(pageBounds));
                // The banner cards float over the page, so their own fills must be opaque solids; the
                // translucent card fill used inside the window would show the page through them.
                Assert.That(BackgroundAlpha(view.FindControl<Grid>("DownloadStatusPanel")!), Is.EqualTo(255));
                Assert.That(BackgroundAlpha(view.FindControl<Grid>("AgentPanel")!), Is.EqualTo(255));
                Assert.That(BackgroundAlpha(view.FindControl<Border>("ErrorBanner")!), Is.EqualTo(255));
                Assert.That(BackgroundAlpha(view.FindControl<Border>("FindPanel")!), Is.EqualTo(255));
            });
            Assert.That(view.FindControl<ProgressBar>("DownloadProgressBar")!.IsIndeterminate, Is.True);
            Assert.That(view.FindControl<ProgressBar>("DownloadProgressBar")!.IsVisible, Is.True);
            Assert.That(view.FindControl<Button>("DismissDownloadStatusButton")!.IsVisible, Is.False);
            // The banner fades and grows in on showing, like the command palette; capture it at rest.
            var bannerScroll = view.FindControl<ScrollViewer>("BannerScroll")!;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return bannerScroll.Opacity == 1 && bannerScroll.RenderTransform is null;
                },
                message: "The progress banner did not settle open."
            );
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), "download-progress-320");
            view.FindControl<Button>("DownloadCancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pending;
            Assert.That(view.FindControl<ProgressBar>("DownloadProgressBar")!.IsVisible, Is.False);
            Assert.That(view.FindControl<Button>("DismissDownloadStatusButton")!.IsVisible, Is.True);
            view.FindControl<Button>("DismissDownloadStatusButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(view.FindControl<Grid>("DownloadStatusPanel")!.IsVisible, Is.False);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [AvaloniaTest]
    public void MenuBookmarksTheCurrentPageUnderItsTitleOrHost()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string file = Path.Combine(root, "profile.json");
        var uri = new Uri("https://example.com/page");
        var profile = new BrowserProfile(file);
        using var vm = new WebBrowserTabViewModel(CreateContext(root), WebBrowserTabViewModel.BlankPage, profile);
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };
        var window = new Window
        {
            Content = view,
            Width = 640,
            Height = 480,
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            window.Show();
            Assert.That(IsMenuItemEnabled(view, Strings.BrowserBookmarkThisPage), Is.False);
            OpenMenu(view, Strings.BrowserBookmarkThisPage);
            Assert.That(profile.Bookmarks, Is.Empty);

            vm.CompleteNavigation(uri, true, false, false);
            vm.SetPageTitle(uri, "Example Page");
            Assert.That(IsMenuItemEnabled(view, Strings.BrowserBookmarkThisPage), Is.True);
            OpenMenu(view, Strings.BrowserBookmarkThisPage);
            Assert.That(profile.Bookmarks, Is.EqualTo(new[] { new BrowserBookmark(uri.AbsoluteUri, "Example Page") }));
            Notification notification = notifications.All.Single();
            Assert.Multiple(() =>
            {
                Assert.That(notification.Type, Is.EqualTo(NotificationType.Success));
                Assert.That(
                    notification.Message,
                    Is.EqualTo(string.Format(Strings.BrowserBookmarkAdded, "Example Page"))
                );
            });

            vm.SetPageTitle(uri, null);
            OpenMenu(view, Strings.BrowserBookmarkThisPage);
            Assert.That(
                new BrowserProfile(file).Bookmarks,
                Is.EqualTo(new[] { new BrowserBookmark(uri.AbsoluteUri, "example.com") })
            );
        }
        finally
        {
            window.Close();
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [AvaloniaTest]
    public void BookmarkSaveFailuresAreReportedWithoutReplacingAPendingDownloadOffer()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var uri = new Uri("https://example.com/page");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"), _ =>
            throw new IOException("write denied")
        );
        using var vm = new WebBrowserTabViewModel(CreateContext(root), uri, profile);
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            DataContext = vm,
            OpensPageDownloadOptionsDirectly = false,
        };
        vm.CompleteNavigation(uri, true, false, false);
        view.OnNativeDownloadRequested(
            new Uri("https://files.example/movie.mp4"),
            "movie.mp4",
            new IdleDownloadSource()
        );
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            OpenMenu(view, Strings.BrowserBookmarkThisPage);
            Notification notification = notifications.All.Single();
            Assert.Multiple(() =>
            {
                Assert.That(profile.Bookmarks, Is.Empty);
                Assert.That(notification.Type, Is.EqualTo(NotificationType.Error));
                Assert.That(
                    notification.Message,
                    Is.EqualTo(string.Format(Strings.BrowserStorageError, "write denied"))
                );
                Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
                Assert.That(
                    view.FindControl<TextBlock>("DownloadStatusText")!.Text,
                    Is.EqualTo(Strings.BrowserPageDownloadRequest)
                );
            });
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [AvaloniaTest]
    public void HistoryOpensOnlyMediaDirectly()
    {
        using var temporary = new TemporaryDirectory();
        Directory.CreateDirectory(temporary.Path);
        string media = Path.Combine(temporary.Path, "clip.mp4");
        string program = Path.Combine(temporary.Path, "Setup.exe");
        File.WriteAllText(media, "media");
        File.WriteAllText(program, "program");
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        profile.AddDownload(new Uri("https://files.example/clip.mp4"), media);
        profile.AddDownload(new Uri("https://files.example/Setup.exe"), program);
        var uri = new Uri("https://example.com/");
        using var vm = new WebBrowserTabViewModel(CreateContext(temporary.Path), uri, profile);
        using var view = new WebBrowserTabView(url => new NativeWebView { Source = url }, () => (true, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.DataContext = vm;
        vm.CompleteNavigation(uri, true, false, false);
        var window = new Window
        {
            Content = view,
            Width = 640,
            Height = 640,
        };
        try
        {
            window.Show();
            OpenMenu(view, Strings.BrowserDownloads);
            Dispatcher.UIThread.RunJobs();
            Button Find(string file, string feature) =>
                view.GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button =>
                        button.Tag is BrowserDownloadRecord record
                        && record.FilePath == file
                        && Beutl.Editor.Components.Helpers.UsageTracking.GetFeature(button) == feature
                    );

            // Opening hands the file to the system, which would run a program; other files keep the folder button.
            Assert.Multiple(() =>
            {
                Assert.That(Find(media, "WebBrowser.OpenHistoryFile").IsVisible, Is.True);
                Assert.That(Find(program, "WebBrowser.OpenHistoryFile").IsVisible, Is.False);
                Assert.That(Find(program, "WebBrowser.OpenHistoryFolder").IsVisible, Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void HistoryOffersNoRetryForAFileThePageGenerated()
    {
        using var temporary = new TemporaryDirectory();
        Directory.CreateDirectory(temporary.Path);
        string media = Path.Combine(temporary.Path, "clip.mp4");
        string readme = Path.Combine(temporary.Path, "README.md");
        File.WriteAllText(media, "media");
        File.WriteAllText(readme, "# Beutl");
        var page = new Uri("https://github.com/b-editor/beutl/blob/main/README.md");
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        profile.AddDownload(new Uri("https://files.example/clip.mp4"), media);
        profile.AddDownload(page, readme, generated: true);
        var uri = new Uri("https://example.com/");
        using var vm = new WebBrowserTabViewModel(CreateContext(temporary.Path), uri, profile);
        using var view = new WebBrowserTabView(url => new NativeWebView { Source = url }, () => (true, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.DataContext = vm;
        vm.CompleteNavigation(uri, true, false, false);
        var window = new Window
        {
            Content = view,
            Width = 640,
            Height = 640,
        };
        try
        {
            window.Show();
            OpenMenu(view, Strings.BrowserDownloads);
            Dispatcher.UIThread.RunJobs();
            Button Find(string file, string feature) =>
                view.GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button =>
                        button.Tag is BrowserDownloadRecord record
                        && record.FilePath == file
                        && Beutl.Editor.Components.Helpers.UsageTracking.GetFeature(button) == feature
                    );

            // Retrying requests the recorded address, which for a generated file is the page that made it.
            Assert.Multiple(() =>
            {
                Assert.That(Find(media, "WebBrowser.RetryHistory").IsVisible, Is.True);
                Assert.That(Find(readme, "WebBrowser.RetryHistory").IsVisible, Is.False);
                Assert.That(Find(readme, "WebBrowser.OpenHistoryFolder").IsVisible, Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void HistoryCardsCanBeDraggedOutAsFiles()
    {
        using var temporary = new TemporaryDirectory();
        Directory.CreateDirectory(temporary.Path);
        string media = Path.Combine(temporary.Path, "clip.mp4");
        File.WriteAllText(media, "media");
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        profile.AddDownload(new Uri("https://files.example/clip.mp4"), media);
        var uri = new Uri("https://example.com/");
        using var vm = new WebBrowserTabViewModel(CreateContext(temporary.Path), uri, profile);
        using var view = new WebBrowserTabView(url => new NativeWebView { Source = url }, () => (true, null, false))
        {
            OpensPageDownloadOptionsDirectly = false,
        };
        view.DataContext = vm;
        vm.CompleteNavigation(uri, true, false, false);
        var window = new Window
        {
            Content = view,
            Width = 640,
            Height = 640,
        };
        try
        {
            window.Show();
            OpenMenu(view, Strings.BrowserDownloads);
            Dispatcher.UIThread.RunJobs();

            var behaviors = view.GetVisualDescendants()
                .OfType<Border>()
                .Where(border => border.DataContext is BrowserDownloadHistoryItem item && item.Record.FilePath == media)
                .SelectMany(Interaction.GetBehaviors)
                .OfType<BrowserDownloadDragBehavior>();
            Assert.That(behaviors, Has.Exactly(1).Items);
        }
        finally
        {
            window.Close();
        }
    }

    private static IEditorContext CreateContext(string root)
    {
        var project = new Project { Uri = new Uri(Path.Combine(root, "project.bep")) };
        var scene = new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) };
        project.Items.Add(scene);
        var context = TestShell.CreateEditorContextMock();
        context
            .Setup(x => x.GetService(typeof(Beutl.Configuration.GlobalConfiguration)))
            .Returns(TestShell.Configuration);
        context.Setup(x => x.GetService(typeof(Beutl.Media.FontManager))).Returns(TestShell.FontManager);
        context.Setup(x => x.GetService(typeof(Beutl.Media.Decoding.DecoderRegistry))).Returns(TestShell.Decoders);
        context.Setup(x => x.GetService(typeof(Beutl.Services.INotificationService))).Returns(TestShell.Notifications);
        context.SetupGet(value => value.Object).Returns(scene);
        context.Setup(value => value.GetService(typeof(IElementAdder))).Returns(new Mock<IElementAdder>().Object);
        return context.Object;
    }

    private static void OpenMenu(WebBrowserTabView view, string text)
    {
        var menu = (FAMenuFlyout)view.FindControl<Button>("BrowserMenuButton")!.Flyout!;
        menu.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Text == text)
            .RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
    }

    private static bool IsMenuItemEnabled(WebBrowserTabView view, string text)
    {
        Button button = view.FindControl<Button>("BrowserMenuButton")!;
        var menu = (FAMenuFlyout)button.Flyout!;
        menu.ShowAt(button);
        HeadlessTestHelpers.Render();
        try
        {
            return menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == text).IsEffectivelyEnabled;
        }
        finally
        {
            menu.Hide();
            HeadlessTestHelpers.Settle();
        }
    }

    // The alpha of the first bordered card under (or being) the control.
    private static byte BackgroundAlpha(Control control)
    {
        Border border = control as Border ?? control.GetVisualDescendants().OfType<Border>().First();
        return ((ISolidColorBrush)border.Background!).Color.A;
    }

    private static void AssertFits(WebBrowserTabView view)
    {
        view.UpdateLayout();
        foreach (
            var control in view.GetVisualDescendants()
                .OfType<Control>()
                .Where(control =>
                    control is Button or TextBlock && control.IsEffectivelyVisible && control.Bounds.Width > 0
                )
        )
        {
            Point position = control.TranslatePoint(default, view)!.Value;
            Assert.That(position.X, Is.GreaterThanOrEqualTo(-1), control.Name);
            Assert.That(position.X + control.Bounds.Width, Is.LessThanOrEqualTo(view.Bounds.Width + 1), control.Name);
        }
    }

    private sealed class IdleDownloadSource : IBrowserDownloadSource
    {
        public Task<string> SaveAsync(
            string directory,
            IProgress<(long Received, long? Total)>? progress,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public void Dispose() { }
    }

    private sealed class PendingMediaHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("The pending request should be canceled.");
        }
    }
}
