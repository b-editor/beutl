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
        Resources["ViewModelToViewConverter"] = PropertyEditorContextToViewConverter.For(surface);
        InitializeComponent();
        if (surface.ShowsFields()) ShowAsFields(surface);
        ExpandTransitionHelper.Attach(variablesToggle, variablesContent);
        ExpandTransitionHelper.Attach(otherClipVariablesToggle, otherClipVariablesList);
    }

    private HtmlClipPropertiesViewModel? ViewModel => DataContext as HtmlClipPropertiesViewModel;

    // In the element panel and in a node every row is as wide as there is room, with the same gap between any two.
    private void ShowAsFields(PropertyEditorSurface surface)
    {
        bool isInNode = surface.IsInNode();
        separator.IsVisible = false;
        FieldLayout.Space(rows);
        FieldLayout.Space(variablesContent);
        variablesContent.Margin = isInNode ? FieldLayout.Content : new(0, PropertyFieldsPanel.Gap, 0, 0);
        if (isInNode) FieldLayout.Indent(variablesContent);
        foreach (Control row in (Control[])
                 [
                     renderErrorBanner, renderWarningsBanner, variablesToggle, otherClipVariablesToggle,
                 ])
        {
            row.Margin = default;
        }

        FieldLayout.PlaceText(emptyVariablesText, default);
        FieldLayout.PlaceText(usesNoVariablesText, default);

        sizeEditors.ItemsPanel = PropertyFieldsPanel.Template;
        sizeEditors.ItemTemplate = PropertyEditorContextToViewConverter.For(surface);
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
