using System.Reactive.Disposables;

using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Threading;

using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.ProjectSystem;

using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.SceneSettingsTab.Views;

public partial class SceneSettingsTabView : UserControl
{
    // Of a time, and of a word with the arrow behind it.
    private const double TimeWidth = 80;
    private const double ChoiceWidth = 100;

    private readonly PropertyLinkSelectionAttachment _linkSelection;
    private readonly CompositeDisposable _disposables = [];

    public SceneSettingsTabView()
    {
        InitializeComponent();
        PropertyFieldsPanel.SetSharedRow(FrameRateComboBox, new SharedRowField(Strings.FrameRate, ChoiceWidth));
        PropertyFieldsPanel.SetSharedRow(StartInputTextBox, new SharedRowField(Strings.StartTime, TimeWidth, StartsPair: true));
        PropertyFieldsPanel.SetSharedRow(DurationInputTextBox, new SharedRowField(Strings.DurationTime, TimeWidth));
        PropertyFieldsPanel.SetSharedRow(channelsField, new SharedRowField(Strings.AudioChannels, ChoiceWidth));
        PropertyFieldsPanel.SetSharedRow(ApplyButton, new SharedRowField(Strings.Apply, ValueWidth: 0));
        PropertyFieldsPanel.SetSharedRow(RevertButton, new SharedRowField(Strings.DiscardChanges, ValueWidth: 0));
        // They take a drag as the numbers of the property panel do, but none has a range to show.
        countEditor.ShowsRange = sampleRateEditor.ShowsRange = masterVolumeEditor.ShowsRange = false;
        InputsList.ItemsPanel = FieldLayout.Rows;
        _linkSelection = new PropertyLinkSelectionAttachment(this, linkSelectionPrompt, hasRows: false);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _linkSelection.SetDataContext(DataContext);
        if (DataContext is SceneSettingsTabViewModel viewModel)
        {
            sizeEditor.Bind(Vector2Editor<int>.FirstValueProperty, viewModel.Width.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_disposables);
            sizeEditor.Bind(Vector2Editor<int>.SecondValueProperty, viewModel.Height.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_disposables);

            countEditor.Bind(NumberEditor<int>.ValueProperty, viewModel.LayerCount.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_disposables);

            sampleRateEditor.Bind(NumberEditor<int>.ValueProperty, viewModel.SampleRate.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_disposables);

            masterVolumeEditor.Bind(NumberEditor<float>.ValueProperty, viewModel.MasterVolume.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_disposables);

            // The tab can come back to the front with the request, so the list is laid out only after it.
            Observable.FromEvent<SceneInput?>(h => viewModel.Inputs.RevealRequested += h, h => viewModel.Inputs.RevealRequested -= h)
                .Subscribe(input => Dispatcher.UIThread.Post(() => Reveal(viewModel.Inputs, input), DispatcherPriority.Loaded))
                .DisposeWith(_disposables);
        }
        else
        {
            _disposables.Clear();
        }
    }

    private void Reveal(SceneInputListViewModel inputs, SceneInput? input)
    {
        if (inputs.Items.FirstOrDefault(item => ReferenceEquals(item.Input, input)) is { } item
            && InputsList.ContainerFromItem(item) is { } row)
        {
            row.BringIntoView();
            EditFlash.Run(row);
        }
        else
        {
            InputsSection.BringIntoView();
        }
    }

    private void AddInput_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SceneSettingsTabViewModel viewModel)
            viewModel.Inputs.TogglePicking();
    }
}
