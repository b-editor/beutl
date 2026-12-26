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
    private readonly PropertyLinkSelectionAttachment _linkSelection;
    private readonly CompositeDisposable _disposables = [];

    public SceneSettingsTabView()
    {
        InitializeComponent();
        _linkSelection = new PropertyLinkSelectionAttachment(this, linkSelectionPrompt, hasRows: false);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _linkSelection.SetDataContext(DataContext);
        if (DataContext is SceneSettingsTabViewModel viewModel)
        {
            sizeEditor
                .Bind(Vector2Editor<int>.FirstValueProperty, viewModel.Width.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_disposables);
            sizeEditor
                .Bind(Vector2Editor<int>.SecondValueProperty, viewModel.Height.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_disposables);

            countEditor
                .Bind(NumberEditor<int>.ValueProperty, viewModel.LayerCount.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_disposables);

            sampleRateEditor
                .Bind(NumberEditor<int>.ValueProperty, viewModel.SampleRate.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_disposables);

            masterVolumeEditor
                .Bind(NumberEditor<float>.ValueProperty, viewModel.MasterVolume.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_disposables);

            // The tab can come back to the front with the request, so the list is laid out only after it.
            Observable
                .FromEvent<SceneInput?>(
                    h => viewModel.Inputs.RevealRequested += h,
                    h => viewModel.Inputs.RevealRequested -= h
                )
                .Subscribe(input =>
                    Dispatcher.UIThread.Post(() => Reveal(viewModel.Inputs, input), DispatcherPriority.Loaded)
                )
                .DisposeWith(_disposables);
        }
        else
        {
            _disposables.Clear();
        }
    }

    private void Reveal(SceneInputListViewModel inputs, SceneInput? input)
    {
        if (
            inputs.Items.FirstOrDefault(item => ReferenceEquals(item.Input, input)) is { } item
            && InputsList.ContainerFromItem(item) is { } row
        )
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
