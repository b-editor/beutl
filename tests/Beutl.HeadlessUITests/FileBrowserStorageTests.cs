using System.Net;
using System.Text.Json.Nodes;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Tools;
using Beutl.Views.Tools;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;
using static Beutl.HeadlessUITests.CloudStorageTests;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class FileBrowserStorageTests
{
    [AvaloniaTest]
    public void MultipleServicesAreListedAndCreatedOnlyWhenSelected()
    {
        var first = new TestProvider("first", "First storage");
        var second = new TestProvider("second", "Second storage");
        using var vm = Create(first, second);
        var view = new FileBrowserTabView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 320,
            Height = 520,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(first.Browsers, Is.Empty);
            Assert.That(second.Browsers, Is.Empty);
            Assert.That(view.FindControl<ItemsControl>("StorageLocations"), Is.Null);
            var menuButton = view.FindControl<Button>("StorageLocationsButton")!;
            var menu = (FAMenuFlyout)menuButton.Flyout!;
            menuButton.Focus();
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessTestHelpers.Render(3);
            Assert.That(menu.IsOpen, Is.True);
            Assert.That(menuButton.Flyout, Is.SameAs(menu));
            FAMenuFlyoutItem[] items = menu.Items.OfType<FAMenuFlyoutItem>().ToArray();
            Assert.That(
                items.Select(item => item.Text),
                Is.EqualTo(new[] { Strings.LocalFiles, first.DisplayName, second.DisplayName })
            );
            Assert.That(items[0].Focus(NavigationMethod.Directional), Is.True);
            TopLevel menuRoot = TopLevel.GetTopLevel(items[0])!;
            menuRoot.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            menuRoot.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.That(items[1].IsFocused, Is.True);
            menuRoot.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            menuRoot.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            HeadlessTestHelpers.Render();
            Assert.That(menu.IsOpen, Is.False);
            Assert.That(vm.ActiveStorageProvider.Value, Is.SameAs(first));
            Assert.That(vm.Header.Value, Is.EqualTo(first.DisplayName));
            Assert.That(first.Browsers, Has.Count.EqualTo(1));

            menuButton.Focus();
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessTestHelpers.Render(3);
            Assert.That(menu.IsOpen, Is.True);
            HeadlessTestHelpers.Click(items[2], move: true);
            Assert.That(menu.IsOpen, Is.False);
            Assert.That(first.Browsers[0].Disposed, Is.True);
            Assert.That(vm.ActiveStorageProvider.Value, Is.SameAs(second));
            Assert.That(second.Browsers, Has.Count.EqualTo(1));
            Assert.That(view.FindControl<ContentControl>("StorageContent")!.IsEffectivelyVisible, Is.True);
            vm.ShowLocalFiles();
            Assert.That(second.Browsers[0].Disposed, Is.True);
            Assert.That(vm.IsStorageView.Value, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ReturningToLocalFilesPreservesTheLocationAndOtherTabsConnection()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"beutl-storage-local-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var provider = new TestProvider("test", "Test storage");
            using var first = Create(provider);
            using var second = Create(provider);
            first.RootPath.Value = directory;
            first.OpenStorage(provider);
            second.OpenStorage(provider);
            first.ShowLocalFiles();
            Assert.That(provider.Browsers[0].Disposed, Is.True);
            Assert.That(provider.Browsers[1].Disposed, Is.False);
            Assert.That(first.IsStorageView.Value, Is.False);
            Assert.That(first.StorageBrowser.Value, Is.Null);
            Assert.That(second.IsStorageView.Value, Is.True);
            Assert.That(first.RootPath.Value, Is.EqualTo(directory));
            Assert.That(first.HasStorageProviders, Is.True);
            first.OpenStorage(provider);
            Assert.That(provider.Browsers, Has.Count.EqualTo(3));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task BeutlConnectionIsLazyAndReturningToLocalCancelsRequestsAndAuthenticationSubscriptions()
    {
        await using BeutlStorage storage = CreateBeutlStorage();
        var (handler, clients, vm) = storage;
        Assert.That(handler.Requests, Is.Empty);
        await storage.OpenAsync();
        CloudStorageViewModel browser = storage.Browser;
        vm.ShowLocalFiles();
        Assert.That(handler.Requests[0].Token.IsCancellationRequested, Is.True);
        handler.Requests[0].Complete(Response());
        SignIn(clients, "b");
        await Task.Delay(50);
        HeadlessTestHelpers.Settle();
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(browser.Items, Is.Empty);
        Assert.That(vm.StorageBrowser.Value, Is.Null);
    }

    [AvaloniaTest]
    public void RecreatedViewsReuseTheBrowserWithoutCreatingAnotherConnection()
    {
        var provider = new TestProvider("test", "Test storage");
        using var vm = Create(provider);
        vm.OpenStorage(provider);
        var window = new Window { Width = 320, Height = 520 };
        try
        {
            window.Content = new FileBrowserTabView { DataContext = vm };
            window.Show();
            HeadlessTestHelpers.Render();
            window.Content = null;
            window.Content = new FileBrowserTabView { DataContext = vm };
            HeadlessTestHelpers.Render();
            Assert.That(provider.Browsers, Has.Count.EqualTo(1));
            Assert.That(provider.Browsers[0].ViewsCreated, Is.EqualTo(2));
            Assert.That(provider.Browsers[0].Disposed, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ViewConfigDropsTheRemovedStorageVisibilitySetting()
    {
        var config = new ViewConfig();
        CoreSerializer.PopulateFromJsonObject(config, new JsonObject { ["ShowStorageServices"] = false });
        Assert.That(CoreSerializer.SerializeToJsonObject(config).ContainsKey("ShowStorageServices"), Is.False);
    }

    [AvaloniaTest]
    public void NoRegisteredServicesHaveNoLocationMenu()
    {
        using var vm = Create();
        var view = new FileBrowserTabView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 320,
            Height = 520,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(view.FindControl<ItemsControl>("StorageLocations"), Is.Null);
            Assert.That(view.FindControl<Button>("StorageLocationsButton")!.IsEffectivelyVisible, Is.False);
            Assert.That(vm.StorageProviders, Is.Empty);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void RegistryRejectsDuplicateIdsAndDisposingDuringCreationDisposesTheNewBrowser()
    {
        var provider = new TestProvider("test", "Test storage");
        Assert.Throws<ArgumentException>(() => new FileBrowserStorageProviderRegistry(provider, provider));
        using var vm = Create(provider);
        provider.OnCreate = vm.Dispose;
        vm.OpenStorage(provider);
        Assert.That(vm.StorageBrowser.Value, Is.Null);
        Assert.That(vm.IsStorageView.Value, Is.False);
        Assert.That(provider.Browsers.Single().Disposed, Is.True);
    }

    [AvaloniaTest]
    public async Task StorageUsesSharedFileItemsAndToolbarNavigation()
    {
        await using BeutlStorage storage = CreateBeutlStorage();
        var (handler, _, vm) = storage;
        await storage.OpenAsync(Response());
        CloudStorageViewModel browser = storage.Browser;
        var view = new FileBrowserTabView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 640,
            Height = 520,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(browser.ViewMode.Value, Is.EqualTo(FileBrowserViewMode.Icon));
            var items = view.GetVisualDescendants().OfType<FileBrowserItemView>().ToArray();
            Assert.That(items, Is.Not.Empty);
            Assert.That(items.All(x => x.IsIconView), Is.True);
            var modeButton = view.GetVisualDescendants()
                .OfType<Button>()
                .Single(x => x.Name == "StorageViewModeButton");
            modeButton.Focus();
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessTestHelpers.Render();
            Assert.That(browser.ViewMode.Value, Is.EqualTo(FileBrowserViewMode.List));
            Assert.That(view.GetVisualDescendants().OfType<FileBrowserItemView>().All(x => !x.IsIconView), Is.True);

            var navigation = browser.OpenFolderAsync(browser.Items[0]);
            await WaitFor(() => handler.Requests.Count == 2);
            handler.Requests[1].Complete(Response(folder: "folder & 日本"));
            await navigation;
            HeadlessTestHelpers.Render();
            Assert.That(
                view.GetVisualDescendants().OfType<TextBlock>().Any(x => x.IsEffectivelyVisible && x.Text == "素材"),
                Is.True,
                "The existing toolbar must observe breadcrumb collection changes."
            );
            var root = view.GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(x => x.IsEffectivelyVisible && x.Text == Strings.CloudStorage);
            var point = root.TranslatePoint(new Point(root.Bounds.Width / 2, root.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await WaitFor(() => browser.Breadcrumbs.Count == 1 && !browser.IsLoading.Value);
            Assert.That(
                handler.Requests,
                Has.Count.EqualTo(2),
                "Returning to a recently visited folder should use its cache."
            );
            Assert.That(browser.Breadcrumbs, Has.Count.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(640, false)]
    [TestCase(320, true)]
    [TestCase(640, true)]
    public async Task IntegratedStorageRemainsUsableAtNarrowWidths(int width, bool light)
    {
        await using BeutlStorage storage = CreateBeutlStorage();
        FileBrowserTabViewModel vm = storage.Tab;
        await storage.OpenAsync(Response(name: "非常に長い日本語の映像素材-September-2026.mp4"));
        var view = new FileBrowserTabView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = 520,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(view.GetVisualDescendants().OfType<CloudStorageView>().Count(), Is.EqualTo(1));
            foreach (var name in new[] { "StorageRefreshButton", "StorageHomeButton", "StorageLocationsButton" })
            {
                var button = view.FindControl<Button>(name)!;
                Assert.That(button.IsEffectivelyVisible, Is.True);
                Assert.That(
                    button.TranslatePoint(default, view)!.Value.X + button.Bounds.Width,
                    Is.LessThanOrEqualTo(width)
                );
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task DraggingMoveOnlyItemsToTheRootBreadcrumbDoesNotExportThem(bool isFolder)
    {
        await using BeutlStorage storage = CreateBeutlStorage();
        var (handler, _, vm) = storage;
        await storage.OpenAsync(Response());
        CloudStorageViewModel browser = storage.Browser;
        var navigation = browser.OpenFolderAsync(browser.Items[0]);
        await WaitFor(() => handler.Requests.Count == 2);
        var response = JsonNode.Parse(Response(folder: "folder & 日本"))!;
        response["entries"]![0]!["actions"] = new JsonArray("move");
        response["entries"]![0]!["kind"] = isFolder ? "folder" : "file";
        handler.Requests[1].Complete(response.ToJsonString());
        await navigation;
        var view = new FileBrowserTabView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 640,
            Height = 520,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            var storageView = view.GetVisualDescendants().OfType<CloudStorageView>().Single();
            var list = storageView.FindControl<ListBox>("StorageItems")!;
            var itemPoint = list.ContainerFromIndex(0)!.TranslatePoint(new Point(20, 20), window)!.Value;
            var root = view.GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(x => x.IsEffectivelyVisible && x.Text == Strings.CloudStorage);
            var rootPoint = root.TranslatePoint(
                new Point(root.Bounds.Width / 2, root.Bounds.Height / 2),
                window
            )!.Value;
            window.MouseDown(itemPoint, MouseButton.Left);
            var toolbarGap = storageView.TranslatePoint(new Point(storageView.Bounds.Width - 2, -1), window)!.Value;
            window.MouseMove(toolbarGap, RawInputModifiers.LeftMouseButton);
            // A folder may be prefetched on focus before the drag captures the pointer.
            var prefetches = handler.Requests.Skip(2).ToArray();
            Assert.That(prefetches.Length, Is.LessThanOrEqualTo(isFolder ? 1 : 0));
            Assert.That(
                prefetches.All(request =>
                    request.Method == HttpMethod.Get && request.Uri.AbsolutePath == "/api/v3/storage/entries"
                ),
                Is.True,
                "Crossing toolbar padding must not start an export."
            );
            foreach (var prefetch in prefetches)
                prefetch.Complete(Response(folder: "file", empty: true));
            int moveIndex = 2 + prefetches.Length;
            window.MouseMove(rootPoint, RawInputModifiers.LeftMouseButton);
            window.MouseUp(rootPoint, MouseButton.Left);
            await WaitFor(() => handler.Requests.Count == moveIndex + 1);
            Assert.That(handler.Requests[moveIndex].Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(handler.Requests[moveIndex].Uri.AbsolutePath, Is.EqualTo("/api/v3/storage/entries/move"));
            var move = JsonNode.Parse(await handler.Requests[moveIndex].ReadBodyAsync())!;
            Assert.That(move["parentId"], Is.Null);
            Assert.That(move["entries"]![0]!["id"]!.GetValue<string>(), Is.EqualTo("file"));
            handler.Requests[moveIndex].Complete("{\"affected\":1}");
            await WaitFor(() => handler.Requests.Count == moveIndex + 2);
            handler.Requests[moveIndex + 1].Complete(Response(folder: "folder & 日本", empty: true));
            await WaitFor(() => !browser.IsLoading.Value);
            Assert.That(handler.Requests, Has.Count.EqualTo(moveIndex + 2));
            Assert.That(browser.ActionError.Value, Is.Null);
            Assert.That(browser.IsTransferring.Value, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task NativeStorageMovesReleaseStagingAfterFolderOrBreadcrumbDrops(bool breadcrumb, bool failure)
    {
        await using BeutlStorage storage = CreateBeutlStorage();
        var (handler, _, vm) = storage;
        string? sourceFolder = breadcrumb ? "folder & 日本" : null;
        await storage.OpenAsync(Response(name: "clip.bin", folder: sourceFolder, fileSize: 8));
        CloudStorageViewModel browser = storage.Browser;
        var view = new FileBrowserTabView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 640,
            Height = 520,
        };
        string? staging = null;
        StorageDragConsumption? consumption = null;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            var storageView = view.GetVisualDescendants().OfType<CloudStorageView>().Single();
            var list = storageView.FindControl<ListBox>("StorageItems")!;
            var press = list.ContainerFromIndex(breadcrumb ? 0 : 1)!.TranslatePoint(new Point(20, 20), window)!.Value;
            Control target = breadcrumb
                ? view.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(x => x.IsEffectivelyVisible && x.Text == Strings.CloudStorage)
                : storageView;
            var dropPoint = breadcrumb
                ? new Point(target.Bounds.Width / 2, target.Bounds.Height / 2)
                : list.ContainerFromIndex(0)!.TranslatePoint(new Point(20, 20), target)!.Value;
            storageView.DragStarter = (_, data) =>
            {
                staging = Path.GetDirectoryName(data.TryGetFile()!.TryGetLocalPath()!)!;
                consumption = data.TryGetValue(StorageDragData.Format)!.Consumption;
                target.RaiseEvent(
                    new DragEventArgs(DragDrop.DropEvent, data, target, dropPoint, KeyModifiers.None)
                    {
                        DragEffects = DragDropEffects.Copy,
                    }
                );
                return Task.FromResult(DragDropEffects.Copy);
            };
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(new Point(700, 40), RawInputModifiers.LeftMouseButton);
            await WaitFor(() => handler.Requests.Count == 2);
            handler.Requests[1].Complete("exported");
            await WaitFor(() => handler.Requests.Count == 3 && consumption != null);
            Assert.That(consumption!.IsClaimed, Is.True);
            Assert.That(consumption.Completion.IsCompleted, Is.False);
            Assert.That(Directory.Exists(staging), Is.True);
            var move = JsonNode.Parse(await handler.Requests[2].ReadBodyAsync())!;
            Assert.That(move["parentId"]?.GetValue<string>(), Is.EqualTo(breadcrumb ? null : "folder & 日本"));
            handler
                .Requests[2]
                .Complete(
                    failure ? "{\"error_code\":\"storageInvalidMove\"}" : "{\"affected\":1}",
                    failure ? HttpStatusCode.Conflict : HttpStatusCode.OK
                );
            await WaitFor(() => handler.Requests.Count == 4);
            handler.Requests[3].Complete(Response(folder: sourceFolder, empty: !failure, fileSize: 8));
            await consumption.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitFor(() => !Directory.Exists(staging));
            Assert.That(handler.Requests, Has.Count.EqualTo(4));
            Assert.That(browser.ActionError.Value != null, Is.EqualTo(failure));
        }
        finally
        {
            window.MouseUp(new Point(700, 40), MouseButton.Left);
            window.Close();
            vm.Dispose();
            foreach (var request in handler.Requests.Where(x => !x.Completion.Task.IsCompleted))
                request.Complete(Response(empty: true));
            if (consumption is { IsClaimed: true })
                await consumption.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            if (staging != null && Directory.Exists(staging))
                Directory.Delete(staging, true);
        }
    }

    private static FileBrowserTabViewModel Create(params IFileBrowserStorageProvider[] providers) =>
        new(TestShell.CreateEditorContextMock().Object, new(providers));

    private static BeutlStorageProvider BeutlProvider(BeutlApiApplication clients) =>
        new(TestShell.Notifications, clients, () => throw new InvalidOperationException("Not used by this test"));

    // A file browser tab that lists the Beutl storage of a signed-in user, served by a fake handler.
    private static BeutlStorage CreateBeutlStorage()
    {
        var handler = new Handler();
        var http = new HttpClient(handler);
        var clients = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        SignIn(clients, "a");
        BeutlStorageProvider provider = BeutlProvider(clients);
        return new BeutlStorage(handler, http, clients, provider, Create(provider));
    }

    private sealed class BeutlStorage(
        Handler handler,
        HttpClient http,
        BeutlApiApplication clients,
        BeutlStorageProvider provider,
        FileBrowserTabViewModel tab
    ) : IAsyncDisposable
    {
        public Handler Handler => handler;

        public FileBrowserTabViewModel Tab => tab;

        public CloudStorageViewModel Browser => (CloudStorageViewModel)tab.StorageBrowser.Value!;

        public void Deconstruct(
            out Handler fakeHandler,
            out BeutlApiApplication apiClients,
            out FileBrowserTabViewModel browserTab
        ) => (fakeHandler, apiClients, browserTab) = (handler, clients, tab);

        // Opens the storage and waits for its first request, which firstResponse answers when it is given.
        public async Task OpenAsync(string? firstResponse = null)
        {
            tab.OpenStorage(provider);
            await WaitFor(() => handler.Requests.Count == 1);
            if (firstResponse is null)
                return;
            handler.Requests[0].Complete(firstResponse);
            await WaitFor(() => !Browser.IsLoading.Value);
        }

        public async ValueTask DisposeAsync()
        {
            tab.Dispose();
            await clients.DisposeAsync();
            http.Dispose();
            handler.Dispose();
        }
    }

    private sealed class TestProvider(string id, string displayName) : IFileBrowserStorageProvider
    {
        public string Id => id;
        public string DisplayName => displayName;
        public List<TestBrowser> Browsers { get; } = [];
        public Action? OnCreate { get; set; }

        public IFileBrowserStorageBrowser CreateBrowser()
        {
            OnCreate?.Invoke();
            var browser = new TestBrowser();
            Browsers.Add(browser);
            return browser;
        }
    }

    private sealed class TestBrowser : IFileBrowserStorageBrowser
    {
        private readonly ReactiveCommand _refresh = new();
        public bool Disposed { get; private set; }
        public int ViewsCreated { get; private set; }
        public ICommand Refresh => _refresh;

        public Control CreateView()
        {
            ViewsCreated++;
            return new TextBlock { Text = "Storage browser" };
        }

        public void Dispose()
        {
            Disposed = true;
            _refresh.Dispose();
        }
    }
}
