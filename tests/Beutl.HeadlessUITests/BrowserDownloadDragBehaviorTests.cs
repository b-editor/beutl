using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Xaml.Interactivity;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Moq;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class BrowserDownloadDragBehaviorTests
{
    [AvaloniaTest]
    public async Task Dragging_a_download_history_item_drags_its_file_out()
    {
        string path = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"download-{Guid.NewGuid():N}.mp4");
        File.WriteAllText(path, "media");
        var item = CreateItem(path);
        var (control, behavior) = CreateCard(item);
        IDataTransfer? transfer = null;
        behavior.DragStarter = (_, data) =>
        {
            transfer = data;
            return Task.FromResult(DragDropEffects.Copy);
        };
        var file = new Mock<IStorageFile>();
        var fileSource = new TaskCompletionSource<IStorageFile?>();
        var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
        storage
            .Setup(provider => provider.TryGetFileFromPathAsync(new Uri(Path.GetFullPath(path))))
            .Returns(fileSource.Task);
        var window = new Window
        {
            Content = control,
            Width = 300,
            Height = 200,
        };
        TestStorageProviderFactory.SetProvider(window, storage.Object);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(item.FileExists, Is.True);
            window.MouseDown(new Point(20, 20), MouseButton.Left);
            window.MouseMove(new Point(22, 22), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle();
            Assert.That(behavior.IsDragging, Is.False, "Moving below the threshold must not start a drag.");
            storage.Verify(provider => provider.TryGetFileFromPathAsync(It.IsAny<Uri>()), Times.Never());

            window.MouseMove(new Point(40, 40), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle();
            Assert.That(behavior.IsDragging, Is.True);
            storage.Verify(provider => provider.TryGetFileFromPathAsync(new Uri(Path.GetFullPath(path))), Times.Once());

            fileSource.SetResult(file.Object);
            HeadlessTestHelpers.Settle();
            Assert.That(transfer, Is.Not.Null);
            IDataTransfer captured = transfer!;
            Assert.That(captured.TryGetFiles()!.Single(), Is.SameAs(file.Object));
            Assert.That(captured.Contains(DataFormat.File), Is.True);
            window.MouseUp(new Point(40, 40), MouseButton.Left);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => !behavior.IsDragging,
                message: "Completing or cancelling the drag must clear the drag state."
            );
        }
        finally
        {
            fileSource.TrySetResult(null);
            window.MouseUp(new Point(40, 40), MouseButton.Left);
            Interaction.GetBehaviors(control).Remove(behavior);
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void Dragging_a_card_of_a_missing_file_starts_no_drag()
    {
        string path = Path.Combine(BeutlHomeIsolation.CurrentHome!, "missing.mp4");
        File.Delete(path);
        var item = CreateItem(path);
        var (control, behavior) = CreateCard(item);
        var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
        var window = new Window
        {
            Content = control,
            Width = 300,
            Height = 200,
        };
        TestStorageProviderFactory.SetProvider(window, storage.Object);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            window.MouseDown(new Point(20, 20), MouseButton.Left);
            window.MouseMove(new Point(40, 40), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle();

            Assert.That(item.FileExists, Is.False);
            Assert.That(behavior.IsDragging, Is.False);
            storage.Verify(provider => provider.TryGetFileFromPathAsync(It.IsAny<Uri>()), Times.Never());
        }
        finally
        {
            window.MouseUp(new Point(40, 40), MouseButton.Left);
            Interaction.GetBehaviors(control).Remove(behavior);
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Dragging_from_a_button_on_the_card_drags_the_file()
    {
        string path = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"download-{Guid.NewGuid():N}.mp4");
        File.WriteAllText(path, "media");
        var item = CreateItem(path);
        var (control, behavior) = CreateCard(item);
        control.Child = new Button
        {
            Width = 100,
            Height = 40,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Content = "Open",
        };
        var file = new Mock<IStorageFile>();
        var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
        storage
            .Setup(provider => provider.TryGetFileFromPathAsync(new Uri(Path.GetFullPath(path))))
            .ReturnsAsync(file.Object);
        var window = new Window
        {
            Content = control,
            Width = 300,
            Height = 200,
        };
        TestStorageProviderFactory.SetProvider(window, storage.Object);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            window.MouseDown(new Point(20, 20), MouseButton.Left);
            window.MouseMove(new Point(40, 40), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle();
            Assert.That(behavior.IsDragging, Is.True);

            window.MouseUp(new Point(40, 40), MouseButton.Left);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => !behavior.IsDragging,
                message: "Completing or cancelling the drag must clear the drag state."
            );
        }
        finally
        {
            window.MouseUp(new Point(40, 40), MouseButton.Left);
            Interaction.GetBehaviors(control).Remove(behavior);
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Releasing_before_the_file_resolves_starts_no_drag()
    {
        string path = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"download-{Guid.NewGuid():N}.mp4");
        File.WriteAllText(path, "media");
        var item = CreateItem(path);
        var (control, behavior) = CreateCard(item);
        int drags = 0;
        behavior.DragStarter = (_, _) =>
        {
            drags++;
            return Task.FromResult(DragDropEffects.Copy);
        };
        var file = new Mock<IStorageFile>();
        var fileSource = new TaskCompletionSource<IStorageFile?>();
        var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
        storage
            .Setup(provider => provider.TryGetFileFromPathAsync(new Uri(Path.GetFullPath(path))))
            .Returns(fileSource.Task);
        var window = new Window
        {
            Content = control,
            Width = 300,
            Height = 200,
        };
        TestStorageProviderFactory.SetProvider(window, storage.Object);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            window.MouseDown(new Point(20, 20), MouseButton.Left);
            window.MouseMove(new Point(40, 40), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle();
            Assert.That(behavior.IsDragging, Is.True);

            window.MouseUp(new Point(40, 40), MouseButton.Left);
            fileSource.SetResult(file.Object);
            HeadlessTestHelpers.Settle();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => !behavior.IsDragging,
                message: "The drag state must clear after the released lookup returns."
            );
            Assert.That(drags, Is.Zero, "A released press must not start a drag.");
        }
        finally
        {
            fileSource.TrySetResult(null);
            window.MouseUp(new Point(40, 40), MouseButton.Left);
            Interaction.GetBehaviors(control).Remove(behavior);
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Dragging_the_download_button_returns_a_pending_download()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var uri = new Uri("https://files.example/clip.mp4");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        var scene = new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) };
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(scene), uri, profile);
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            DataContext = vm,
        };
        var window = new Window
        {
            Content = view,
            Width = 640,
            Height = 640,
        };
        try
        {
            window.Show();
            Task<WebBrowserTabView.BrowserDownloadOptions?> pending = view.ChooseDownloadOptionsAsync(
                uri,
                default,
                "clip.mp4"
            );
            HeadlessTestHelpers.Render();

            var options = (BrowserDownloadOptionsView)
                view.FindControl<ContentControl>("DownloadOptionsContent")!.Content!;
            Func<string, BrowserDownloadDragData?> create = options.DragDataFactory!;
            BrowserDownloadDragData? payload = null;
            options.DragDataFactory = directory => payload = create(directory);
            Button confirm = options.FindControl<Button>("ConfirmDownloadButton")!;
            var behavior = Interaction.GetBehaviors(confirm).OfType<BrowserDownloadDragBehavior>().Single();
            IDataTransfer? transfer = null;
            behavior.DragStarter = (_, data) =>
            {
                transfer = data;
                return Task.FromResult(DragDropEffects.Copy);
            };
            // The dialog grows in on showing; drag it at rest, as a user would.
            var card = view.FindControl<Border>("DownloadOptionsCard")!;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return card.Opacity == 1 && card.RenderTransform is null;
                },
                message: "The download options did not settle open."
            );
            Point point = confirm
                .TranslatePoint(new Point(confirm.Bounds.Width / 2, confirm.Bounds.Height / 2), window)!
                .Value;

            window.MouseDown(point, MouseButton.Left);
            window.MouseMove(point + new Point(10, 10), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle();

            var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.Not.Null);
                Assert.That(result!.DraggedFile, Is.Not.Null);
                Assert.That(payload, Is.Not.Null);
                Assert.That(payload!.File, Is.SameAs(result.DraggedFile!.Task));
                Assert.That(result.Directory, Is.EqualTo(options.SelectedDirectory));
            }

            Assert.That(transfer, Is.Not.Null);
            IDataTransfer capturedTransfer = transfer!;
            BrowserDownloadDragData? pendingItem = capturedTransfer.TryGetValue(BrowserDownloadDragData.Format);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pendingItem, Is.SameAs(payload));
                Assert.That(pendingItem!.SourceUrl, Is.EqualTo(uri.AbsoluteUri));
                Assert.That(capturedTransfer.Contains(DataFormat.Text), Is.True);
                Assert.That(capturedTransfer.TryGetText(), Is.EqualTo(BrowserDownloadDragBehavior.NativeDragText));
            }

            result!.DraggedFile!.TrySetResult(null);
            window.MouseUp(point + new Point(10, 10), MouseButton.Left);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_dragged_download_completes_with_the_saved_file()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var uri = new Uri("https://files.example/clip.mp4");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        var scene = new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) };
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(scene), uri, profile);
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false))
        {
            DataContext = vm,
        };
        var dragged = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        view.DownloadOptionsSelector = (_, _) =>
            Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(root, false) { DraggedFile = dragged });

        await view.DownloadMediaAsync(uri, "clip.mp4", source: new MemoryDownloadSource("clip.mp4", [1, 2, 3]));

        string? file = await dragged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(file, Is.Not.Null);
            Assert.That(File.Exists(file), Is.True);
            Assert.That(profile.Downloads.Single().FilePath, Is.EqualTo(file));
        }
    }

    private static BrowserDownloadHistoryItem CreateItem(string path) =>
        new(
            new BrowserDownloadRecord("https://files.example/download.mp4", path, DateTimeOffset.UtcNow),
            canImport: true
        );

    private static (Border Control, BrowserDownloadDragBehavior Behavior) CreateCard(BrowserDownloadHistoryItem item)
    {
        var control = new Border { Background = Brushes.White, DataContext = item };
        var behavior = new BrowserDownloadDragBehavior();
        Interaction.GetBehaviors(control).Add(behavior);
        return (control, behavior);
    }

    private sealed class MemoryDownloadSource(string name, byte[] content) : IBrowserDownloadSource
    {
        public async Task<string> SaveAsync(
            string directory,
            IProgress<(long Received, long? Total)>? progress,
            CancellationToken cancellationToken
        )
        {
            using var input = new MemoryStream(content);
            return await BrowserMediaDownload.SaveAsync(
                input,
                directory,
                name,
                progress,
                cancellationToken,
                content.Length
            );
        }

        public void Dispose() { }
    }
}
