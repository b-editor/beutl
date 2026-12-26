using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Api.Services.SettingsSync;
using Beutl.Controls;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;

namespace Beutl.Pages.SettingsPages;

// The "Settings sync" section of the Account settings page (#5088).
public partial class SettingsSyncSection : UserControl
{
    private IDisposable? _expansion;

    public SettingsSyncSection()
    {
        InitializeComponent();
    }

    private SettingsSyncSectionViewModel? ViewModel => DataContext as SettingsSyncSectionViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        FollowExpansion();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FollowExpansion();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _expansion?.Dispose();
        _expansion = null;
    }

    // The details open when sync turns on, and the user may fold them. A confirmation inside them opens them again.
    private void FollowExpansion()
    {
        _expansion?.Dispose();
        _expansion = null;
        if (ViewModel is not { } viewModel || !this.IsAttachedToVisualTree())
            return;

        _expansion = new CompositeDisposable(
            viewModel.IsOn.Subscribe(on => Item.IsExpanded = on),
            viewModel.IsConfirmingDelete.Where(confirming => confirming).Subscribe(_ => Item.IsExpanded = true),
            viewModel
                .IsOn.CombineLatest(viewModel.IsConfirmingImport, (_, confirming) => confirming)
                .Subscribe(FollowImportConfirmation)
        );
    }

    private async void OnTurnOnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel && sender is Control anchor && await viewModel.BeginTurnOnAsync())
            ShowChoiceMenu(anchor, PlacementMode.BottomEdgeAlignedRight, viewModel.TurnOnAsync);
    }

    private async void OnCategoryClick(object? sender, RoutedEventArgs e)
    {
        if (
            ViewModel is not { } viewModel
            || sender is not CheckBox { DataContext: SettingsSyncCategoryViewModel category } box
        )
        {
            return;
        }

        // The box shows what sync reports rather than the click: the menu may be dismissed, and the server may refuse.
        bool turnOn = box.IsChecked == true;
        box.SetCurrentValue(ToggleButton.IsCheckedProperty, category.IsOn.Value);
        if (!turnOn)
            await viewModel.TurnOffAsync(category);
        else if (await viewModel.BeginTurnOnAsync(category))
            ShowChoiceMenu(box, PlacementMode.BottomEdgeAlignedLeft, choice => viewModel.TurnOnAsync(category, choice));
    }

    // One click chooses and turns sync on. The last line says what neither choice changes.
    private static void ShowChoiceMenu(
        Control anchor,
        PlacementMode placement,
        Func<SettingsSyncEnableChoice, Task> turnOn
    )
    {
        var menu = new FAMenuFlyout { Placement = placement };
        menu.Items.Add(ChoiceItem(SettingsStrings.SettingsSync_UseCloud, SettingsSyncEnableChoice.UseCloud));
        menu.Items.Add(ChoiceItem(SettingsStrings.SettingsSync_ReplaceCloud, SettingsSyncEnableChoice.ReplaceCloud));
        menu.Items.Add(new FAMenuFlyoutSeparator());
        menu.Items.Add(new FAMenuFlyoutItem { Text = SettingsStrings.SettingsSync_ChoiceNote, IsEnabled = false });
        menu.ShowAt(anchor);

        FAMenuFlyoutItem ChoiceItem(string text, SettingsSyncEnableChoice choice)
        {
            var item = new FAMenuFlyoutItem { Text = text };
            item.Click += async (_, _) => await turnOn(choice);
            return item;
        }
    }

    // Reached only when no button took the press: one that waits is disabled, and the press lands on the area behind it.
    private void OnActionAreaPointerPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;

    private async void OnSyncNowClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
            await viewModel.SyncNowAsync();
    }

    private async void OnTurnOffClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
            await viewModel.TurnOffAsync();
    }

    private void OnDeleteCloudDataClick(object? sender, RoutedEventArgs e) => ViewModel?.RequestDeleteCloudData();

    private async void OnConfirmDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
            await viewModel.DeleteCloudDataAsync();
    }

    private void OnCancelDeleteClick(object? sender, RoutedEventArgs e) => ViewModel?.CancelDeleteCloudData();

    private void OnRenameClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel || RowOf(sender) is not { } row)
            return;

        viewModel.BeginRename(row);
        // The box is hidden until the row changes mode.
        if ((sender as Visual)?.FindAncestorOfType<OptionsDisplayItem>() is { } item)
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (
                        item.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is
                        { IsEffectivelyVisible: true } box
                    )
                    {
                        box.Focus();
                        box.SelectAll();
                    }
                },
                DispatcherPriority.Loaded
            );
        }
    }

    private async void OnEnvironmentNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } viewModel || RowOf(sender) is not { } row)
            return;

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await viewModel.CommitRenameAsync(row);
        }
        else if (e.Key == Key.Escape)
        {
            // Handled, so that Esc leaves the box and not the dialog.
            e.Handled = true;
            viewModel.CancelRowAction(row);
        }
    }

    private async void OnSaveNameClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel && RowOf(sender) is { } row)
            await viewModel.CommitRenameAsync(row);
    }

    private void OnRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel && RowOf(sender) is { } row)
            viewModel.RequestRemove(row);
    }

    private async void OnConfirmRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel && RowOf(sender) is { } row)
            await viewModel.RemoveAsync(row);
    }

    private void OnCancelRowClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel && RowOf(sender) is { } row)
            viewModel.CancelRowAction(row);
    }

    private static SettingsSyncEnvironmentViewModel? RowOf(object? sender) =>
        (sender as StyledElement)?.DataContext as SettingsSyncEnvironmentViewModel;
}
