using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

internal sealed partial class ElementHeadView : UserControl
{
    // Between the name and what the element is.
    public const string Gap = "\u2002";

    // Below this width the fields take a row each, and the name needs the room of the lock button.
    private const double NarrowWidth = PropertyFieldsPanel.MinTwoColumnsWidth + 2 * 8;

    private IDisposable? _colorSubscription;

    public ElementHeadView()
    {
        InitializeComponent();
    }

    private ElementHeadViewModel? ViewModel => DataContext as ElementHeadViewModel;

    // The tab that shows the element, whose list of all properties the menu opens.
    private ElementPropertyTabViewModel? Tab =>
        this.FindLogicalAncestorOfType<ElementPropertyTabView>()?.DataContext as ElementPropertyTabViewModel;

    private EngineObject? MainObject =>
        ViewModel is { } viewModel ? ElementKind.FindMainObject(viewModel.Element) : null;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        EndRename(commit: false);
        _colorSubscription?.Dispose();
        _colorSubscription = ViewModel?.Color.Subscribe(color =>
            tileIcon.Foreground = new ImmutableSolidColorBrush(ColorGenerator.GetTextColor(color))
        );
        ShowTimes(this.IsAttachedToVisualTree());
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ShowTimes(true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ShowTimes(false);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        bool isNarrow = e.NewSize.Width < NarrowWidth;
        lockButton.IsVisible = !isNarrow;
        lockItem.IsVisible = isNarrow;
    }

    private void ShowTimes(bool shown)
    {
        if (ViewModel is { } viewModel)
            viewModel.TimeLine.IsShown = shown;
    }

    private void TimeLineSeekRequested(object? sender, MediaTime e) => ViewModel?.TimeLine.Seek(e);

    // The buttons show the state of the element, which the click changes, so they do not change it themselves.
    private void VisibilityClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        viewModel.ToggleEnabled();
        visibilityButton.IsChecked = viewModel.IsEnabled.Value;
    }

    private void LockClick(object? sender, RoutedEventArgs e) => ViewModel?.ToggleLocked();

    private void TitleDoubleTapped(object? sender, TappedEventArgs e) => BeginRename();

    private void RenameClick(object? sender, RoutedEventArgs e) => BeginRename();

    private void BeginRename()
    {
        if (ViewModel is not { CanEdit.Value: true } viewModel)
            return;

        nameBox.Text = viewModel.Element.Name.Value;
        nameBox.IsVisible = true;
        title.IsVisible = false;
        // The menu gives the focus back when it closes, so the box takes it after that.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (nameBox.IsVisible && nameBox.Focus())
                    nameBox.SelectAll();
            },
            DispatcherPriority.Input
        );
    }

    private void EndRename(bool commit)
    {
        if (!nameBox.IsVisible)
            return;

        string name = nameBox.Text ?? "";
        nameBox.IsVisible = false;
        title.IsVisible = true;
        if (commit)
            ViewModel?.Rename(name);
    }

    private void NameBoxLostFocus(object? sender, RoutedEventArgs e) => EndRename(commit: true);

    private void NameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape))
            return;

        EndRename(commit: e.Key == Key.Enter);
        e.Handled = true;
    }

    private void MenuOpening(object? sender, EventArgs e)
    {
        sendToAgentItem.IsEnabled =
            Tab?.GetService<IEditorContext>() is { } editor && AgentComposerLauncher.IsAvailable(editor);
    }

    private void AllPropertiesClick(object? sender, RoutedEventArgs e)
    {
        if (Tab is { } tab)
            tab.ShowsAllProperties.Value = true;
    }

    private void SaveAsTemplateClick(object? sender, RoutedEventArgs e)
    {
        if (Tab is not { } tab || MainObject is not { } obj)
            return;

        var templates = tab.GetRequiredService<ObjectTemplateService>();
        TemplateSaving.ShowSaveFlyout(
            tab.GetRequiredService<INotificationService>(),
            templates,
            tab.GetService<Media.FontManager>(),
            menuButton,
            obj,
            templates.GetUniqueName(TypeDisplayHelpers.GetLocalizedName(obj.GetType())),
            showAtPointer: false
        );
    }

    private async void SendToAgentClick(object? sender, RoutedEventArgs e)
    {
        if (Tab?.GetService<IEditorContext>() is { } editor && MainObject is { } obj)
            await AgentComposerLauncher.SendObjectAsync(editor, obj);
    }
}
