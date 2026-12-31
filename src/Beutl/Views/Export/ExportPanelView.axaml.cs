using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.Services;
using Beutl.ViewModels.Export;
using Microsoft.Extensions.Logging;

namespace Beutl.Views.Export;

internal sealed partial class ExportPanelView : UserControl
{
    // How long a button says that it has copied something.
    private static readonly TimeSpan s_copied = TimeSpan.FromSeconds(2);

    private readonly ILogger _logger = Log.CreateLogger<ExportPanelView>();
    private readonly SerialDisposable _pages = new();
    private TopLevel? _window;

    public ExportPanelView()
    {
        InitializeComponent();
        exportTab.SizeChanged += (_, _) => PlaceUnderline(animated: false);
        queueTab.SizeChanged += (_, _) => PlaceUnderline(animated: false);
        fileName.LostFocus += (_, _) => ViewModel?.CompleteName();
        savePreset.Click += (_, _) => SavePreset();
        presetName.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;

            SavePreset();
            e.Handled = true;
        };
        presetName.TextChanged += (_, _) => savePreset.IsEnabled = !string.IsNullOrWhiteSpace(presetName.Text);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // Another scene has a page of its own, on which the line stands at once.
        bool first = true;
        _pages.Disposable = ViewModel?.IsQueueTab.Subscribe(_ =>
        {
            PlaceUnderline(animated: !first);
            first = false;
        });
    }

    // Under the tab of the page that shows.
    private void PlaceUnderline(bool animated)
    {
        if (ViewModel is not { } viewModel) return;

        Rect tab = (viewModel.IsQueueTab.Value ? queueTab : exportTab).Bounds;
        if (tab.Width <= 0) return;

        (double fromX, double fromWidth) = (underline.Margin.Left, underline.Width);
        if (!animated || !IsVisible || double.IsNaN(fromWidth) || UiMotion.IsReduced(underline))
        {
            UiMotion.Cancel(underline);
            Place(1);
        }
        else
        {
            UiMotion.Run(underline, UiMotion.Normal, Place);
        }

        void Place(double progress)
        {
            underline.Margin = new Thickness(fromX + ((tab.X - fromX) * progress), 0, 0, 0);
            underline.Width = fromWidth is double.NaN ? tab.Width : fromWidth + ((tab.Width - fromWidth) * progress);
        }
    }

    private FlyoutBase PresetFlyout => FlyoutBase.GetAttachedFlyout(more)!;

    private ExportPanelViewModel? ViewModel => DataContext as ExportPanelViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this);
        _window?.AddHandler(KeyDownEvent, OnWindowKeyDown);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _window?.RemoveHandler(KeyDownEvent, OnWindowKeyDown);
        _window = null;
    }

    // Escape closes the panel wherever the focus is, unless something else had a use for the key. From the details it goes back.
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled || ViewModel is not { IsOpen.Value: true } viewModel) return;

        if (viewModel.IsDetailsPage.Value && IsKeyboardFocusWithin) viewModel.ShowExport();
        else viewModel.Close();
        e.Handled = true;
    }

    private async void ChooseFolderClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel && await ChooseFolderAsync(viewModel.Folder.Value) is { } folder) viewModel.SetFolder(folder);
    }

    // The export that failed goes on in the other folder.
    private async void ChangeFolderClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel && JobOf(sender) is { } job && await ChooseFolderAsync(viewModel.Folder.Value) is { } folder)
            viewModel.ExportTo(job.Item, folder);
    }

    private async Task<string?> ChooseFolderAsync(string start)
    {
        if (TopLevel.GetTopLevel(this) is not { } window) return null;

        try
        {
            IStorageFolder? startFolder = await window.StorageProvider.TryGetFolderFromPathAsync(start);
            return await FolderPicker.PickAsync(window.StorageProvider, title: null, startFolder);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The folder of an export could not be chosen.");
            return null;
        }
    }

    // A menu of the computers as they are now.
    private void ShowComputersClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;

        var manage = new MenuItem { Header = ExportStrings.ManageComputers };
        manage.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window window) await viewModel.ManageComputersAsync(window);
        };
        Control[] items = [.. viewModel.GetComputers().Select(CreateComputerItem), new Separator(), manage];
        new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight, ItemsSource = items }.ShowAt(computers);
    }

    private static MenuItem CreateComputerItem(ExportComputerOption computer)
    {
        var item = new MenuItem { Header = computer.Name, ToggleType = MenuItemToggleType.CheckBox, IsChecked = computer.IsSelected };
        item.Click += (_, _) => computer.Select();
        if (computer.Detail is null) return item;

        var detail = new TextBlock
        {
            Text = computer.Detail,
            [Grid.ColumnProperty] = 1,
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondaryBrush"),
        };
        item.Header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 24, Children = { new TextBlock { Text = computer.Name }, detail } };
        return item;
    }

    // Asks for the name where the menu was.
    private void SaveAsPresetClick(object? sender, RoutedEventArgs e)
    {
        presetName.Text = ViewModel?.PresetName;
        Dispatcher.UIThread.Post(() =>
        {
            PresetFlyout.ShowAt(more);
            presetName.Focus();
            presetName.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void SavePreset()
    {
        if (string.IsNullOrWhiteSpace(presetName.Text)) return;

        ViewModel?.SavePreset(presetName.Text);
        PresetFlyout.Hide();
    }

    private void ToggleDetailClick(object? sender, RoutedEventArgs e)
    {
        failureDetail.IsVisible = !failureDetail.IsVisible;
        ((Button)sender!).Content = failureDetail.IsVisible ? ExportStrings.HideDetails : ExportStrings.ShowDetails;
    }

    private static ExportJobViewModel? JobOf(object? sender) => (sender as Control)?.DataContext as ExportJobViewModel;

    private void OpenJobFolderClick(object? sender, RoutedEventArgs e)
    {
        if (JobOf(sender)?.Item.Result?.File is { } path) ExportNotices.OpenContainingFolder(path);
    }

    private async void PlayClick(object? sender, RoutedEventArgs e)
    {
        if (JobOf(sender)?.Item.Result?.File is not { } path || TopLevel.GetTopLevel(this) is not { } window) return;

        try
        {
            if (File.Exists(path)) await window.Launcher.LaunchFileInfoAsync(new FileInfo(path));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The exported file could not be opened.");
        }
    }

    // For the description of a video, where the sites read the chapters.
    private async void CopyChaptersClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || JobOf(sender)?.Item.Result?.Chapters is not { } chapters || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        try
        {
            await clipboard.SetTextAsync(chapters);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The chapters could not be copied.");
            return;
        }

        button.Content = ExportStrings.Copied;
        await Task.Delay(s_copied);
        button.Content = ExportStrings.CopyChapters;
    }

    private async void CopyFileClick(object? sender, RoutedEventArgs e)
    {
        if (JobOf(sender)?.Item.Result?.File is not { } path || TopLevel.GetTopLevel(this) is not { Clipboard: { } clipboard } window) return;

        try
        {
            if (await window.StorageProvider.TryGetFileFromPathAsync(new Uri(path)) is not { } file) return;

            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile(file));
            await clipboard.SetDataAsync(data);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The exported file could not be copied.");
        }
    }
}
