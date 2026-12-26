using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.Helpers;

namespace Beutl.Editor.Components.AgentTab.Views;

internal sealed partial class AgentModelPickerView : UserControl
{
    // What the picker of a composer has under the lists: its permission mode.
    public static readonly StyledProperty<Control?> FooterProperty = AvaloniaProperty.Register<
        AgentModelPickerView,
        Control?
    >(nameof(Footer));

    private IAgentModelPicker? _viewModel;

    public AgentModelPickerView()
    {
        InitializeComponent();
        ModelSearchBox.AddHandler(KeyDownEvent, OnSearchBoxKeyDown);
        PickerListNavigation.ConfirmOnClickOrEnter(ModelRows, OnModelConfirmed);
        PickerListNavigation.ConfirmOnClickOrEnter(EffortRows, OnEffortConfirmed);
        AgentViewModelTracker.Track<IAgentModelPicker>(this, AttachViewModel);
    }

    public Control? Footer
    {
        get => GetValue(FooterProperty);
        set => SetValue(FooterProperty, value);
    }

    internal void FocusSearch() => ModelSearchBox.Focus();

    internal void Resize(double composerWidth, double availableHeight)
    {
        Width = Math.Clamp(composerWidth - 16, 220, 500);
        PickerBody.Height = Math.Clamp(availableHeight - 56, 160, 306);
        bool compact = Width < 342;
        PickerBody.ColumnDefinitions[2].Width = new GridLength(
            compact ? 0
            : Width < 435 ? 128
            : 156
        );
        PickerBody.RowDefinitions[1].Height = new GridLength(compact ? PickerBody.Height / 2 : 0);
        Grid.SetRowSpan(ProviderRail, compact ? 2 : 1);
        Grid.SetColumn(EffortPane, compact ? 1 : 2);
        Grid.SetRow(EffortPane, compact ? 1 : 0);
        EffortPane.BorderThickness = compact ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
    }

    private void AttachViewModel(IAgentModelPicker? viewModel)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = viewModel;
        if (_viewModel is not null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        SyncSelections();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (
            e.PropertyName
            is nameof(IAgentModelPicker.ModelRows)
                or nameof(IAgentModelPicker.SelectedModelRow)
                or nameof(IAgentModelPicker.ModelEfforts)
                or nameof(IAgentModelPicker.SelectedEffortRow)
                or null
                or ""
        )
        {
            SyncSelections();
        }
    }

    private void SyncSelections()
    {
        ModelRows.SelectedItem = _viewModel?.SelectedModelRow;
        EffortRows.SelectedItem = _viewModel?.SelectedEffortRow;
    }

    private async void OnBrowseProvider(object? sender, RoutedEventArgs e)
    {
        if (
            sender is ToggleButton { DataContext: AgentModelProviderRow row } toggle
            && DataContext is IAgentModelPicker viewModel
        )
        {
            toggle.IsChecked = true;
            FocusSearch();
            await viewModel.BrowseModelsAsync(row.Provider);
        }
    }

    private async void OnModelConfirmed(object item)
    {
        if (item is AgentModelRow row && DataContext is IAgentModelPicker viewModel)
        {
            await viewModel.ChooseModelAsync(row);
            SyncSelections();
        }
    }

    private async void OnEffortConfirmed(object item)
    {
        if (item is AgentEffortRow row && DataContext is IAgentModelPicker viewModel)
        {
            await viewModel.ChooseEffortAsync(row);
            SyncSelections();
        }
    }

    private void OnShowMoreModels(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAgentModelPicker viewModel)
        {
            FocusSearch();
            viewModel.ExpandModelList();
        }
    }

    // The picker lists the providers that are set up; the dimmed marks and the plus open the page that adds another
    // one. The picker is in a flyout's popup, whose top level is not the window the settings dialog should be owned by.
    private async void OnSetUpProvider(object? sender, RoutedEventArgs e) => await OpenProviderSettingsAsync();

    private async void OnSetUpProviders(object? sender, RoutedEventArgs e) => await OpenProviderSettingsAsync();

    private async Task OpenProviderSettingsAsync()
    {
        Window? owner = TopLevel.GetTopLevel(this) as Window ?? AppHelper.GetTopLevel() as Window;
        if (DataContext is IAgentModelPicker viewModel && owner is not null)
            await viewModel.OpenAiAgentSettingsAsync(owner);
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (
            DataContext is not IAgentModelPicker viewModel
            || e.KeyModifiers != KeyModifiers.None
            || AgentTabView.IsComposing(e)
        )
            return;

        if (e.Key is Key.Up or Key.Down && ModelRows.ItemCount > 0)
        {
            PickerListNavigation.MoveSelection(ModelRows, e);
        }
        else if (e.Key == Key.Enter && viewModel.ModelRows.FirstOrDefault(row => row.CanSelect) is { } first)
        {
            e.Handled = true;
            OnModelConfirmed(ModelRows.SelectedItem is AgentModelRow { CanSelect: true } selected ? selected : first);
        }
    }
}
