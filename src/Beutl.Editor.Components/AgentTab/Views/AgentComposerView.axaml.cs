using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.Helpers;

namespace Beutl.Editor.Components.AgentTab.Views;

internal sealed partial class AgentComposerView : UserControl
{
    private const double CompactPermissionThreshold = 330;
    private const double CompactPermissionThresholdWithScene = 420;
    private AgentTabViewModel? _viewModel;

    public AgentComposerView()
    {
        InitializeComponent();
        PromptBox.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);
        PromptBox.PastingFromClipboard += OnPromptPasting;
        PromptBox.PropertyChanged += OnPromptBoxPropertyChanged;
        PromptBox.GotFocus += (_, _) => QueueSuggestionsRefresh();
        PromptBox.LostFocus += (_, _) => EndSuggestions();
        SuggestionsList.AddHandler(PointerReleasedEvent, OnSuggestionPointerReleased, RoutingStrategies.Tunnel);
        ComposerCard.PropertyChanged += OnComposerCardPropertyChanged;
        ComposerCard.AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        ComposerCard.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        ComposerCard.AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        ComposerCard.AddHandler(DragDrop.DropEvent, OnDrop);
        AgentViewModelTracker.Track<AgentTabViewModel>(this, AttachViewModel);
    }

    public bool FocusPrompt()
    {
        if (!PromptBox.Focus() && !PromptBox.IsFocused)
            return false;
        PromptBox.CaretIndex = PromptBox.Text?.Length ?? 0;
        return true;
    }

    internal bool IsModelPickerOpen => ModelButton.Flyout?.IsOpen == true;

    // Whether the prompt has the caret in a list item, where Tab and Shift+Tab indent the item.
    internal bool PromptTakesTab => PromptBox.IsFocused && PromptBox.TakesTabForList;

    internal void OpenModelPicker()
    {
        if (IsModelPickerOpen)
            ModelPicker.FocusSearch();
        else
            ModelButton.Flyout?.ShowAt(ModelButton);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        UpdatePermissionCompact();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdatePermissionCompact();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EndSuggestions();
        ComposerCard.Classes.Set("dragover", false);
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachViewModel(AgentTabViewModel? viewModel)
    {
        CloseSuggestions();
        if (_viewModel is not null)
        {
            _viewModel.ResetMentionCandidates();
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.ComposerSuggestionsChanged -= QueueSuggestionsRefresh;
        }
        _viewModel = viewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.ComposerSuggestionsChanged += QueueSuggestionsRefresh;
        }
        _dismissedToken = null;
        QueueSuggestionsRefresh();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AgentTabViewModel.IncludeSceneContext) or nameof(AgentTabViewModel.ShowProviderSignInHint) or null or "")
            UpdatePermissionCompact();
        if (e.PropertyName is nameof(AgentTabViewModel.CanManage) or nameof(AgentTabViewModel.ShowComposer) or null or "")
        {
            if (_viewModel is not { CanManage: true, ShowComposer: true })
                ComposerCard.Classes.Set("dragover", false);
            QueueSuggestionsRefresh();
        }
    }

    private void OnComposerCardPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty)
        {
            UpdatePermissionCompact();
            QueueSuggestionsRefresh();
        }
    }

    private void UpdatePermissionCompact()
    {
        double width = ComposerCard.Bounds.Width;
        var model = DataContext as AgentTabViewModel;
        bool signIn = model?.ShowProviderSignInHint == true;
        double threshold = model?.IncludeSceneContext == true ? CompactPermissionThresholdWithScene : CompactPermissionThreshold;
        PermissionPicker.IsCompact = width > 0 && width < threshold + (signIn ? ProviderSignInHint.MaxWidth : 0);
        bool compact = signIn && width < CompactPermissionThresholdWithScene;
        SceneContextLabel.IsVisible = !compact;
        SceneContextSeparator.Margin = new Thickness(compact ? 0 : 6, 0);
        ModelButton.Padding = new Thickness(compact ? 2 : 7, 3);
    }

    private void OnRemoveSceneContext(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AgentTabViewModel { CanManage: true } viewModel)
            viewModel.IncludeSceneContext = false;
    }

    private async void OnPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not AgentTabViewModel viewModel || e.Key == Key.ImeProcessed || HasActiveComposition())
            return;

        KeyModifiers command = KeyGestureHelper.GetCommandModifier();
        bool commandPressed = e.KeyModifiers == command;
        bool alternateModifiersPressed = e.KeyModifiers == (command | KeyModifiers.Shift);
        if (SuggestionsPopup.IsOpen
            && (e.KeyModifiers == KeyModifiers.None || (e.Key == Key.Enter && (commandPressed || alternateModifiersPressed)))
            && HandleSuggestionKey(e.Key))
        {
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers == KeyModifiers.None && (e.Key is Key.Up or Key.Down) && PromptBox.SelectionStart == PromptBox.SelectionEnd)
        {
            bool previous = e.Key == Key.Up;
            if (viewModel.RecallPrompt(previous ? -1 : 1, IsAtHistoryBoundary(previous)))
            {
                e.Handled = true;
                int caret = previous ? 0 : PromptBox.Text?.Length ?? 0;
                PromptBox.CaretIndex = PromptBox.SelectionStart = PromptBox.SelectionEnd = caret;
            }
            return;
        }
        if (e.Key != Key.Enter)
            return;

        bool sendWithCommand = viewModel.ComposerSendKey == AgentComposerSendKey.CtrlEnter;
        bool alternate = viewModel.IsRunning && (sendWithCommand ? alternateModifiersPressed : commandPressed);
        bool send = commandPressed || (!sendWithCommand && e.KeyModifiers == KeyModifiers.None);
        if (!alternate && !send)
            return;

        e.Handled = true;
        if (alternate)
            await viewModel.SendAlternateAsync();
        else
            await viewModel.SendAsync();
    }

    private bool HasActiveComposition() => PromptBox.IsComposing;

    private bool IsAtHistoryBoundary(bool previous)
    {
        if (PromptBox.MarkdownPresenter is not { } presenter)
            return true;
        var layout = presenter.TextLayout;
        int line = layout.GetLineIndexFromCharacterIndex(PromptBox.CaretIndex, trailingEdge: false);
        return previous ? line <= 0 : line == layout.TextLines.Count - 1;
    }

    private void OnModelPickerOpening(object? sender, EventArgs e)
    {
        if (sender is Flyout flyout && ModelButton.TranslatePoint(default, ComposerCard) is { } anchor)
        {
            flyout.VerticalOffset = -anchor.Y - 6;
            flyout.HorizontalOffset = ComposerCard.Bounds.Width - anchor.X - ModelButton.Bounds.Width;
        }
        var top = TopLevel.GetTopLevel(this);
        double height = top is null ? 380 : ComposerCard.TranslatePoint(default, top)?.Y ?? top.Bounds.Height;
        ModelPicker.Resize(ComposerCard.Bounds.Width, height);
    }

    private async void OnModelPickerOpened(object? sender, EventArgs e)
    {
        if (DataContext is AgentTabViewModel viewModel)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ModelButton.Flyout?.IsOpen == true)
                    ModelPicker.FocusSearch();
            }, DispatcherPriority.Input);
            await viewModel.OpenModelPickerAsync();
        }
    }

    private async void OnAttachFile(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AgentTabViewModel viewModel || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return;
        await viewModel.PickFilesAsync(async () =>
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = AgentStrings.AttachFile,
                AllowMultiple = true
            });
            using var ownership = SharedFilePickerOptions.OwnStorageFiles(files);
            return files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
        });
    }
}
