using Avalonia;
using Avalonia.Controls;
using Beutl.ViewModels.Export;

namespace Beutl.Views.Export;

// Shows the control that an extension gives its output, which starts it through the queue.
internal sealed class ExportExtensionHost : Decorator
{
    public static readonly StyledProperty<ExportExtensionOutput?> OutputProperty =
        AvaloniaProperty.Register<ExportExtensionHost, ExportExtensionOutput?>(nameof(Output));

    public ExportExtensionOutput? Output
    {
        get => GetValue(OutputProperty);
        set => SetValue(OutputProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OutputProperty) Child = Output?.CreateControl();
    }
}
