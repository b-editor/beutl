using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Editor.Components.AudioVisualizerTab.ViewModels;
using Beutl.Editor.Components.Helpers;

namespace Beutl.Editor.Components.AudioVisualizerTab.Views;

public sealed partial class AudioVisualizerTabView : UserControl
{
    private readonly CompositeDisposable _settings = [];

    public AudioVisualizerTabView()
    {
        InitializeComponent();
        SmoothingField.Limit(0, 95, 1);
        MinDecibelsField.Limit(-120, -40, 1);
        // A right click resets them, in place of the menu of their text.
        SmoothingField.AddHandler(ContextRequestedEvent, (_, e) => e.Handled = true, RoutingStrategies.Tunnel);
        MinDecibelsField.AddHandler(ContextRequestedEvent, (_, e) => e.Handled = true, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _settings.Clear();
        if (DataContext is not AudioVisualizerTabViewModel viewModel) return;

        SmoothingField.Connect(viewModel.Smoothing).DisposeWith(_settings);
        MinDecibelsField.Connect(viewModel.MinDecibels).DisposeWith(_settings);
    }

    // Right-click on a setting control resets it to its default. The control's
    // Tag carries the view-model property name to reset; this keeps the wiring
    // declarative in XAML without needing per-control click handlers.
    private void OnSettingPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control control) return;
        if (control.Tag is not string propertyName) return;
        if (DataContext is not AudioVisualizerTabViewModel vm) return;

        var props = e.GetCurrentPoint(control).Properties;
        if (!props.IsRightButtonPressed) return;

        vm.ResetSetting(propertyName);
        e.Handled = true;
    }
}
