using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.LogicalTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Extensibility;

namespace Beutl.Controls.Converters;

public sealed class PropertyEditorContextToViewConverter(bool hideMenu) : IValueConverter, IDataTemplate
{
    public static readonly PropertyEditorContextToViewConverter Instance = new(false);
    public static readonly PropertyEditorContextToViewConverter HideMenu = new(true);
    public static readonly PropertyEditorContextToViewConverter Field = new(false) { Surface = PropertyEditorSurface.Field };
    internal static readonly PropertyEditorContextToViewConverter FieldWithoutMenu = new(true) { Surface = PropertyEditorSurface.Field };
    internal static readonly PropertyEditorContextToViewConverter NodeObject = new(false) { Surface = PropertyEditorSurface.NodeObject };

    private PropertyEditorSurface Surface { get; init; } = PropertyEditorSurface.Panel;

    // For the editors nested in one that shows on surface.
    internal static PropertyEditorContextToViewConverter For(PropertyEditorSurface surface)
        => surface.IsInNode() ? NodeObject : surface.ShowsFields() ? Field : Instance;

    public Control? Build(object? param)
    {
        return param is IPropertyEditorContext viewModel ? CreateControl(viewModel) : null;
    }

    public bool Match(object? data) => data is IPropertyEditorContext;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is IPropertyEditorContext viewModel ? CreateControl(viewModel) : BindingNotification.Null;
    }

    private Control CreateControl(IPropertyEditorContext viewModel)
    {
        if (PropertyEditorHost.TryCreateControl(viewModel, Surface, out var control))
        {
            if (hideMenu)
                HideMenuOf(control);

            if (viewModel is IServiceProvider services
                && services.GetService(typeof(IPropertyEditorControlHost)) is IPropertyEditorControlHost host)
                return host.WrapEditor(viewModel, control);

            if (viewModel is IOptionalEditor { HasContent: { } hasContent })
                control[!Visual.IsVisibleProperty] = hasContent.ToBinding();

            return control;
        }
        else
        {
            return new Label
            {
                Height = 24,
                Margin = new Thickness(0, 4),
                Content = viewModel.Extension.DisplayName
            };
        }
    }

    // The row may sit in a host's wrapper, so find it rather than expect the control itself to be the editor.
    private static void HideMenuOf(Control control)
    {
        if (control is PropertyEditor editor)
        {
            editor.MenuContent = null;
            return;
        }

        foreach (ILogical child in control.GetLogicalChildren())
        {
            if (child is Control nested)
                HideMenuOf(nested);
        }
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return BindingNotification.Null;
    }
}
