using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.HtmlClipProperties.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Graphics;

namespace Beutl.Editor.Components.HtmlClipProperties.Views;

public sealed partial class HtmlClipPropertiesEditor : UserControl
{
    public HtmlClipPropertiesEditor()
        : this(PropertyEditorSurface.Panel)
    {
    }

    internal HtmlClipPropertiesEditor(PropertyEditorSurface surface)
    {
        bool isField = surface == PropertyEditorSurface.Field;
        Resources["ViewModelToViewConverter"] = isField
            ? PropertyEditorContextToViewConverter.Field
            : PropertyEditorContextToViewConverter.Instance;
        InitializeComponent();
        if (isField) ShowAsFields();
        ExpandTransitionHelper.Attach(variablesToggle, variablesContent);
        ExpandTransitionHelper.Attach(otherClipVariablesToggle, otherClipVariablesList);
    }

    private HtmlClipPropertiesViewModel? ViewModel => DataContext as HtmlClipPropertiesViewModel;

    // In the element panel every row is as wide as the panel lets it, with the same gap between any two.
    private void ShowAsFields()
    {
        separator.IsVisible = false;
        rows.Spacing = PropertyFieldsPanel.Gap;
        variablesContent.Spacing = PropertyFieldsPanel.Gap;
        variablesContent.Margin = new(0, PropertyFieldsPanel.Gap, 0, 0);
        foreach (Control row in (Control[])
                 [
                     renderErrorBanner, renderWarningsBanner, variablesToggle, otherClipVariablesToggle,
                 ])
        {
            row.Margin = default;
        }

        // Where the texts in the fields start.
        emptyVariablesText.Margin = usesNoVariablesText.Margin = default;

        variablesList.ItemsPanel = PropertyFieldsPanel.Template;
        otherClipVariablesList.ItemsPanel = PropertyFieldsPanel.Template;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ViewModel?.FollowCompositions();
    }

    private void SyncVariables_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.SyncVariables();

    private void AddTextVariable_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.AddVariable(typeof(HtmlTextVariable));

    private void AddNumberVariable_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.AddVariable(typeof(HtmlNumberVariable));

    private void AddColorVariable_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.AddVariable(typeof(HtmlColorVariable));

    private void AddBooleanVariable_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.AddVariable(typeof(HtmlBooleanVariable));
}
