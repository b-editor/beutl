using Avalonia.Controls;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.DelayAnimationProperties.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;

namespace Beutl.Editor.Components.DelayAnimationProperties.Views;

public sealed partial class DelayAnimationPropertiesEditor : UserControl
{
    private readonly CompositeDisposable _subscriptions = [];

    public DelayAnimationPropertiesEditor()
        : this(PropertyEditorSurface.Panel)
    {
    }

    internal DelayAnimationPropertiesEditor(PropertyEditorSurface surface)
    {
        Resources["ViewModelToViewConverter"] = PropertyEditorContextToViewConverter.Instance;
        InitializeComponent();
        if (surface != PropertyEditorSurface.Field) return;

        rows.Spacing = PropertyFieldsPanel.Gap;
        chart.Margin = default;
        properties.ItemsPanel = PropertyFieldsPanel.Template;
        properties.ItemTemplate = PropertyEditorContextToViewConverter.Field;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _subscriptions.Clear();
        if (DataContext is not DelayAnimationPropertiesViewModel viewModel) return;

        properties.ItemsSource = viewModel.Properties;
        _subscriptions.Add(viewModel.Chart.Subscribe(shown =>
        {
            chart.IsVisible = shown is not null;
            bars.Chart = shown;
            count.Text = shown?.Count;
            lastStart.Text = shown?.LastStart;
        }));
        _subscriptions.Add(viewModel.Time.Subscribe(time => bars.Time = time));
        _subscriptions.Add(viewModel.IsCurrent.Subscribe(isCurrent => chart.Opacity = isCurrent ? 1 : 0.4));
    }
}
