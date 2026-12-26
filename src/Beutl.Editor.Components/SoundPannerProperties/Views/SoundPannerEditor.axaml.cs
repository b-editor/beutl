using Avalonia;
using Avalonia.Controls;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.PropertyEditors.Views;

namespace Beutl.Editor.Components.SoundPannerProperties.Views;

public sealed partial class SoundPannerEditor : UserControl
{
    public SoundPannerEditor()
        : this(PropertyEditorSurface.Panel) { }

    internal SoundPannerEditor(PropertyEditorSurface surface)
    {
        bool isField = surface == PropertyEditorSurface.Field;
        Resources["ViewModelToViewConverter"] = isField
            ? PropertyEditorContextToViewConverter.Field
            : PropertyEditorContextToViewConverter.Instance;
        InitializeComponent();
        if (isField)
            ShowAsFields();
        ExpandTransitionHelper.Attach(expandToggle, content);
    }

    // In the element panel the balance is a field of its own, above the rest that opens.
    private void ShowAsFields()
    {
        const double Gap = PropertyFieldsPanel.Gap;
        controls.Children.Remove(PanControl);
        rows.Children.Add(PanControl);
        PanControl.Margin = new Thickness(0, 0, 0, Gap);
        expandToggle.Margin = default;
        controls.Spacing = Gap;
        Panner.Margin = default;
        PositionControls.Spacing = Gap;
    }
}
