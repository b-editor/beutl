using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.Helpers;

namespace Beutl.Editor.Components.AgentTab.Views;

internal sealed partial class AgentComposerView : UserControl
{
    // In a card narrower than these the permission mode shows as its icon, whatever else the row under the prompt holds.
    private const double CompactPermissionThreshold = 330;
    private const double CompactPermissionThresholdWithScene = 420;
    private readonly double _modelButtonMaxWidth;
    private AgentTabViewModel? _viewModel;
    private bool _isCardNarrow;

    // What the row under the prompt gives up to fit, in this order. The model's name is shortened after all of them.
    private enum RowFit
    {
        Everything,
        ModeAsIcon,
        SceneAsIcon,
        // The space around the divider and inside the model's button.
        Tight,
        HintAsIcon
    }

    // With the sign-in hint the row leaves this much of its width unused: what a wider layout of the tab is about to take from
    // it, so that a wider tab does not show less.
    internal double RoomTakenByWiderTab
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            BottomRow.InvalidateMeasure();
        }
    }

    public AgentComposerView()
    {
        InitializeComponent();
        _modelButtonMaxWidth = ModelButton.MaxWidth;
        BottomRow.Fitting = FitBottomRow;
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
        RefitBottomRow();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RefitBottomRow();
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
        if (e.PropertyName is nameof(AgentTabViewModel.IncludeSceneContext) or nameof(AgentTabViewModel.ShowProviderSignInHint)
            or nameof(AgentTabViewModel.SelectedPermissionMode) or nameof(AgentTabViewModel.PermissionModes)
            or nameof(AgentTabViewModel.ShortModelName) or nameof(AgentTabViewModel.ReasoningEffortLabel) or null or "")
        {
            RefitBottomRow();
        }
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
            RefitBottomRow();
            QueueSuggestionsRefresh();
        }
    }

    private void RefitBottomRow()
    {
        double width = ComposerCard.Bounds.Width;
        double threshold = (DataContext as AgentTabViewModel)?.IncludeSceneContext == true
            ? CompactPermissionThresholdWithScene
            : CompactPermissionThreshold;
        _isCardNarrow = width > 0 && width < threshold;
        BottomRow.InvalidateMeasure();
    }

    // Runs before the row is measured. With the sign-in hint the row has more to show, in words whose length differs between
    // languages and providers, so it measures what fits instead of going by the card's width.
    private void FitBottomRow(double room)
    {
        var fit = _isCardNarrow ? RowFit.ModeAsIcon : RowFit.Everything;
        if ((DataContext as AgentTabViewModel)?.ShowProviderSignInHint == true)
        {
            while (fit < RowFit.HintAsIcon && MeasureBottomRow(fit) > room - RoomTakenByWiderTab)
                fit++;
        }
        ShowBottomRow(fit);
    }

    private double MeasureBottomRow(RowFit fit)
    {
        ShowBottomRow(fit);
        ForgetBottomRowSizes();
        double width = BottomRow.ColumnSpacing * (BottomRow.ColumnDefinitions.Count - 1);
        foreach (Control part in BottomRow.Children)
        {
            part.Measure(Size.Infinity);
            width += part.DesiredSize.Width;
        }
        return width;
    }

    private void ShowBottomRow(RowFit fit)
    {
        bool modeAsIcon = fit >= RowFit.ModeAsIcon;
        bool sceneName = fit < RowFit.SceneAsIcon;
        bool tight = fit >= RowFit.Tight;
        bool hintWords = fit < RowFit.HintAsIcon;
        var separator = new Thickness(tight ? 0 : 6, 0);
        var padding = new Thickness(tight ? 2 : 7, 3);
        // The button's greatest width gives up what its padding does, as layout rounds it at this scale, so that the name has
        // the same room in every stage and a wider tab never shortens it.
        double scale = LayoutHelper.GetLayoutScale(ModelButton);
        double maxWidth = _modelButtonMaxWidth
            - 2 * (LayoutHelper.RoundLayoutValue(7, scale) - LayoutHelper.RoundLayoutValue(padding.Left, scale));
        if (PermissionPicker.IsCompact == modeAsIcon && SceneContextLabel.IsVisible == sceneName
            && SceneContextSeparator.Margin == separator && ProviderSignInHintText.IsVisible == hintWords
            && ModelButton.MaxWidth == maxWidth)
        {
            return;
        }

        PermissionPicker.IsCompact = modeAsIcon;
        SceneContextLabel.IsVisible = sceneName;
        SceneContextSeparator.Margin = separator;
        ModelButton.Padding = padding;
        ModelButton.MaxWidth = maxWidth;
        ProviderSignInHintText.IsVisible = hintWords;
        ForgetBottomRowSizes();
    }

    // What changes deep inside a part, such as a label that is hidden, reaches the part only once the layout runs again.
    private void ForgetBottomRowSizes()
    {
        foreach (Layoutable element in BottomRow.GetVisualDescendants().OfType<Layoutable>())
            element.InvalidateMeasure();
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
