using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.ColorGradingProperties.ViewModels;
using Beutl.Editor.Components.ColorGradingTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ColorGradingProperties.Views;

public sealed partial class ColorGradingPropertiesEditor : UserControl
{
    public ColorGradingPropertiesEditor()
        : this(PropertyEditorSurface.Panel)
    {
    }

    internal ColorGradingPropertiesEditor(PropertyEditorSurface surface)
    {
        bool isField = surface.ShowsFields();
        Resources["ViewModelToViewConverter"] = isField
            ? PropertyEditorContextToViewConverter.Field
            : PropertyEditorContextToViewConverter.Instance;
        InitializeComponent();
        if (isField)
        {
            // The effect's own row opens and closes there, so its fields need no button for that.
            rows.Margin = default;
            FieldLayout.Space(rows);
            openButton.IsVisible = false;
            openField.IsVisible = true;
            expandProps.IsVisible = false;
            propsItemsControl.ItemsPanel = PropertyFieldsPanel.Template;
            propsItemsControl.ItemTemplate = PropertyEditorContextToViewConverter.Field;
        }
        else
        {
            // Opens and closes like the other editors in the property tab, and takes its first state, before the
            // IsExpanded binding has a data context, without any motion.
            ExpandTransitionHelper.Attach(expandProps, propsItemsControl);
        }
    }

    private void OpenTabClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ColorGradingPropertiesViewModel context &&
            context.GetService<IEditorContext>() is { } editorContext &&
            context.TryGetColorGrading() is { } colorGrading)
        {
            var toolTab = ToolTabReuse.Find<ColorGradingTabViewModel>(
                              editorContext,
                              t => t.Effect.Value == colorGrading,
                              t => t.Effect.Value is null,
                              retargetAnyOpen: true)
                          ?? new ColorGradingTabViewModel(editorContext);

            toolTab.Effect.Value = colorGrading;

            editorContext.OpenToolTab(toolTab);
        }
    }

}
