using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Views;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;
using PixelSize = Beutl.Media.PixelSize;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

internal sealed partial class ScenePanelView : UserControl
{
    // Of a word with the arrow behind it, and of an icon beside the text of a button.
    private const double ChoiceWidth = 100;
    private const double IconWidth = 14;

    private readonly CompositeDisposable _disposables = [];
    private readonly CaptionTemplateChooser _captionTemplateChooser = new();
    private bool _restoresScroll;

    // The menu of the shapes that was opened last, for tests.
    internal FAMenuFlyout? CopyMenu { get; private set; }

    public ScenePanelView()
    {
        InitializeComponent();
        PropertyFieldsPanel.SetSharedRow(importButton, new SharedRowField(Strings.PropertyPanel_ImportMedia, IconWidth));
        PropertyFieldsPanel.SetSharedRow(addTextButton, new SharedRowField(Strings.PropertyPanel_AddText, IconWidth));
        PropertyFieldsPanel.SetSharedRow(aspectField, new SharedRowField(ExportStrings.AspectRatio, ChoiceWidth));
        PropertyFieldsPanel.SetSharedRow(frameRateBox, new SharedRowField(Strings.FrameRate, ChoiceWidth));
        PropertyFieldsPanel.SetSharedRow(startEditor, PropertyFieldsPanel.CreateSharedRow(startEditor, startsPair: true));
        PropertyFieldsPanel.SetSharedRow(channelsField, new SharedRowField(ExportStrings.AudioChannels, ChoiceWidth));
        // They take a drag as the numbers of an element do, but none has a range to show.
        layersEditor.ShowsRange = sampleRateEditor.ShowsRange = masterVolumeEditor.ShowsRange = false;
        inputsList.ItemsPanel = FieldLayout.Rows;
        // A rate is chosen from the list, or typed.
        frameRateBox.DropDownClosed += FrameRateConfirmed;
        frameRateBox.LostFocus += FrameRateConfirmed;
        scrollViewer.GetObservable(ScrollViewer.OffsetProperty).Skip(1).Subscribe(offset =>
        {
            if (!_restoresScroll && ViewModel is { } viewModel) viewModel.ScrollOffset = offset;
        });
    }

    private ScenePanelViewModel? ViewModel => DataContext as ScenePanelViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _disposables.Clear();
        if (ViewModel is not { } viewModel) return;

        _restoresScroll = true;
        viewModel.FrameSize.Subscribe(ShowSize).DisposeWith(_disposables);
        Confirm(sizeEditor, () => viewModel.SetFrameSizeAsync(new PixelSize(sizeEditor.FirstValue, sizeEditor.SecondValue)),
            () => ShowSize(viewModel.FrameSize.Value));
        viewModel.FrameRate.Subscribe(ShowFrameRate).DisposeWith(_disposables);
        Connect(startEditor, MediaTimeEditor.ValueProperty, viewModel.Start, _ => viewModel.SetStartAsync(startEditor.Text));
        Connect(durationEditor, MediaTimeEditor.ValueProperty, viewModel.Duration, _ => viewModel.SetDurationAsync(durationEditor.Text));
        Connect(sampleRateEditor, NumberEditor<int>.ValueProperty, viewModel.SampleRate, viewModel.SetSampleRateAsync);
        Connect(layersEditor, NumberEditor<int>.ValueProperty, viewModel.LayerCount, count => Task.FromResult(viewModel.SetLayerCount(count)));

        viewModel.MasterVolume.Subscribe(volume => masterVolumeEditor.Value = volume).DisposeWith(_disposables);
        masterVolumeEditor.AddDisposableHandler(PropertyEditor.ValueChangedEvent,
                (_, _) => masterVolumeEditor.Value = viewModel.PreviewMasterVolume(masterVolumeEditor.Value))
            .DisposeWith(_disposables);
        masterVolumeEditor.AddDisposableHandler(PropertyEditor.ValueConfirmedEvent, (_, _) => viewModel.ConfirmMasterVolume())
            .DisposeWith(_disposables);

        // The panel can come to the front with the request, so the list is laid out only after it.
        viewModel.Inputs.PendingReveal.Where(reveal => reveal is not null)
            .Subscribe(_ => Dispatcher.UIThread.Post(RevealInput, DispatcherPriority.Loaded))
            .DisposeWith(_disposables);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size size = base.ArrangeOverride(finalSize);
        if (_restoresScroll)
        {
            // How far it can scroll is known only now.
            _restoresScroll = false;
            if (ViewModel is { } viewModel) scrollViewer.Offset = viewModel.ScrollOffset;
        }

        return size;
    }

    // Shows a setting in the editor, and applies what is confirmed there.
    private void Connect<T>(
        PropertyEditor editor, DirectPropertyBase<T> property, IReadOnlyReactiveProperty<T> setting, Func<T, Task<bool>> apply)
    {
        setting.Subscribe(value => editor.SetValue(property, value)).DisposeWith(_disposables);
        Confirm(editor, () => apply(editor.GetValue(property)), () => editor.SetValue(property, setting.Value));
    }

    // What the scene cannot be, or already is, goes back to the value that it has.
    private void Confirm(PropertyEditor editor, Func<Task<bool>> apply, Action show)
        => editor.AddDisposableHandler(PropertyEditor.ValueConfirmedEvent, async (_, _) =>
            {
                if (!await apply()) show();
            })
            .DisposeWith(_disposables);

    private void ShowSize(PixelSize size)
    {
        sizeEditor.FirstValue = size.Width;
        sizeEditor.SecondValue = size.Height;
        aspectBox.SelectedItem = SceneFrameShape.All.FirstOrDefault(shape => shape.Size == size);
    }

    private void ShowFrameRate(string rate)
    {
        frameRateBox.SelectedItem = FrameRateText.Presets.FirstOrDefault(preset => preset == rate);
        frameRateBox.Text = rate;
    }

    private async void AspectSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (aspectBox.SelectedItem is SceneFrameShape shape && ViewModel is { } viewModel)
            await viewModel.SetFrameSizeAsync(shape.Size);
    }

    private async void ChannelsSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (channelsBox.SelectedIndex >= 0 && ViewModel is { } viewModel)
            await viewModel.SetChannelLayoutAsync((SpeakerLayout)channelsBox.SelectedIndex);
    }

    private async void FrameRateConfirmed(object? sender, EventArgs e)
    {
        if (!frameRateBox.IsDropDownOpen && ViewModel is { } viewModel && !await viewModel.SetFrameRateAsync(frameRateBox.Text))
            ShowFrameRate(viewModel.FrameRate.Value);
    }

    private async void FitDurationClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel) await viewModel.FitDurationAsync();
    }

    private void CopyClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;

        var menu = new FAMenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (FAMenuFlyoutItem item in viewModel.CreateCopyItems()) menu.Items.Add(item);
        CopyMenu = menu;
        menu.ShowAt(copyButton);
    }

    // For the tab, which stays when the panel gives way to an element while the picker is open.
    private async void ImportClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
            await viewModel.ImportMediaAsync(this.FindAncestorOfType<ElementPropertyTabView>() ?? (Control)this, _captionTemplateChooser);
    }

    private async void AddTextClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel) await viewModel.AddTextAsync();
    }

    private void AddInputClick(object? sender, RoutedEventArgs e) => ViewModel?.Inputs.TogglePicking();

    private void TimeLineSeekRequested(object? sender, MediaTime e) => ViewModel?.Seek(e);

    private void RevealInput()
    {
        if (ViewModel?.Inputs is not { PendingReveal: { Value: { } reveal } pending } inputs) return;

        pending.Value = null;
        if (inputs.Items.FirstOrDefault(item => ReferenceEquals(item.Input, reveal.Input)) is { } item
            && inputsList.ContainerFromItem(item) is { } row)
        {
            row.BringIntoView();
            EditFlash.Run(row);
        }
        else
        {
            inputsSection.BringIntoView();
        }
    }
}
