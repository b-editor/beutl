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
    {
        Resources["ViewModelToViewConverter"] = PropertyEditorContextToViewConverter.Instance;
        InitializeComponent();
        ExpandTransitionHelper.Attach(variablesToggle, variablesContent);
        ExpandTransitionHelper.Attach(otherClipVariablesToggle, otherClipVariablesList);
    }

    private HtmlClipPropertiesViewModel? ViewModel => DataContext as HtmlClipPropertiesViewModel;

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
