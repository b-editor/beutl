using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.LogicalTree;
using Beutl.Controls.Converters;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.NoiseReductionProperties.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.NoiseReductionProperties.Views;

public sealed partial class NoiseReductionPropertiesEditor : UserControl
{
    private readonly CompositeDisposable _subscriptions = [];
    private readonly PropertyEditorSurface _surface;

    public NoiseReductionPropertiesEditor()
        : this(PropertyEditorSurface.Panel)
    {
    }

    internal NoiseReductionPropertiesEditor(PropertyEditorSurface surface)
    {
        _surface = surface;
        InitializeComponent();
        if (surface.ShowsFields())
        {
            rows.Spacing = PropertyFieldsPanel.Gap;
            properties.ItemsPanel = PropertyFieldsPanel.Template;
        }

        status.ActionClick += () => (DataContext as NoiseReductionPropertiesViewModel)?.Act();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _subscriptions.Clear();
        if (DataContext is not NoiseReductionPropertiesViewModel viewModel) return;

        var converter = PropertyEditorContextToViewConverter.For(_surface);
        properties.ItemTemplate = new FuncDataTemplate<object?>(
            (item, _) => Build(viewModel, converter, item), supportsRecycling: false);
        properties.ItemsSource = viewModel.Properties;
        _subscriptions.Add(viewModel.Status.Subscribe(status.Show));
        _subscriptions.Add(viewModel.KeepsVoiceOnly.Subscribe(_ => ShowRows(viewModel)));
    }

    private static Control? Build(
        NoiseReductionPropertiesViewModel viewModel, PropertyEditorContextToViewConverter converter, object? item)
    {
        if (item is not IPropertyEditorContext context || converter.Build(context) is not { } control) return null;

        control.IsVisible = viewModel.Shows(context);
        if ((control as NoiseReductionKeepEditor ?? control.GetLogicalDescendants().OfType<NoiseReductionKeepEditor>().FirstOrDefault()) is { } keep)
            keep.AllowsVoiceOnly = viewModel.AllowsVoiceOnly;
        return control;
    }

    private void ShowRows(NoiseReductionPropertiesViewModel viewModel)
    {
        foreach (IPropertyEditorContext context in viewModel.Properties)
        {
            if (properties.ContainerFromItem(context) is ContentPresenter { Child: { } control })
                control.IsVisible = viewModel.Shows(context);
        }
    }
}
