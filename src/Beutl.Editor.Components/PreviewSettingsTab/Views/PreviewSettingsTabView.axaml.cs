using Avalonia.Controls;
using Avalonia.Data;
using Beutl.Controls.Converters;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;

namespace Beutl.Editor.Components.PreviewSettingsTab.Views;

public partial class PreviewSettingsTabView : UserControl
{
    // Of a word with the arrow behind it, and of a list of ratios.
    private const double ChoiceWidth = 100;
    private const double RatiosWidth = 160;

    private IDisposable? _opacity;

    public PreviewSettingsTabView()
    {
        Resources["FieldTemplate"] = PropertyEditorContextToViewConverter.FieldWithoutMenu;
        InitializeComponent();
        PropertyFieldsPanel.SetSharedRow(renderQualityField, new SharedRowField(Strings.PreviewRenderQuality, ChoiceWidth));
        PropertyFieldsPanel.SetSharedRow(sourceField, new SharedRowField(Strings.PreviewSource, ChoiceWidth));
        PropertyFieldsPanel.SetSharedRow(AspectRatiosBox, new SharedRowField(Strings.PreviewGuide_AspectRatios, RatiosWidth));
        PropertyFieldsPanel.SetSharedRow(presetField, new SharedRowField(Strings.PreviewGuide_Preset, RatiosWidth));
        // A setting that is at the end of its range already does not change, and then the binding does not take back what
        // was typed or dragged beyond it.
        guideOpacityEditor.ValueChanged += (_, _) =>
        {
            if (DataContext is PreviewSettingsTabViewModel viewModel)
                guideOpacityEditor.Value = viewModel.Guides.OpacityPercent.Value;
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _opacity?.Dispose();
        // The generic editor's value takes no XAML binding.
        _opacity = DataContext is PreviewSettingsTabViewModel viewModel
            ? guideOpacityEditor.Bind(NumberEditor<double>.ValueProperty, viewModel.Guides.OpacityPercent.ToPropertyBinding(BindingMode.TwoWay))
            : null;
    }
}
