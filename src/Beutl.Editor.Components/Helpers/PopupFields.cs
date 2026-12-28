using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Extensibility;
using Reactive.Bindings;

namespace Beutl.Editor.Components.Helpers;

// The fields of the property panel for what is no property of an object, such as the values that a popup asks for.
internal static class PopupFields
{
    public static NumberSliderEditor<T> CreateNumber<T>(string name, T value, T min, T max, T step, string? format = null)
        where T : INumber<T>
    {
        var field = new NumberSliderEditor<T>
        {
            Header = name,
            NumberFormat = format,
            Value = value,
            // Writes the text anew, which for a zero does not have the format yet.
            EditorStyle = PropertyEditorStyle.Field,
            ShowsRange = false,
            [!StyledElement.ThemeProperty] = new DynamicResourceExtension("NumberSliderFieldEditorTheme"),
        };
        field.Limit(min, max, step);
        return field;
    }

    public static TextBox CreateText(string name) => new()
    {
        Tag = name,
        [!StyledElement.ThemeProperty] = new DynamicResourceExtension("PropertyFieldNamedTextBox"),
    };

    public static Border CreateChoice(string name, ComboBox choice)
    {
        choice.Tag = name;
        choice[!StyledElement.ThemeProperty] = new DynamicResourceExtension("PropertyFieldComboBox");
        return new Border
        {
            Child = choice,
            [!StyledElement.ThemeProperty] = new DynamicResourceExtension("PropertyFieldBorder"),
        };
    }

    // Keeps what is typed or dragged within the range.
    public static void Limit<T>(this NumberSliderEditor<T> field, T min, T max, T step)
        where T : INumber<T>
    {
        field.Minimum = double.CreateSaturating(min);
        field.Maximum = double.CreateSaturating(max);
        field.SmallChange = step;
        field.LargeChange = step * T.CreateTruncating(10);
        field.ValueChanged += (_, _) => field.Value = T.Clamp(field.Value, min, max);
    }

    // Whether every number of a popup can be confirmed. A text that is no number stays in its box with the value from before
    // it, so the first of those boxes gets the focus instead.
    public static bool CanConfirm(Control popup)
    {
        TextBox? invalid = popup.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(DataValidationErrors.GetHasErrors);
        invalid?.Focus();
        return invalid is null;
    }

    // Shows a setting and applies each change to it at once.
    public static IDisposable Connect<T>(this NumberSliderEditor<T> field, IReactiveProperty<T> setting)
        where T : INumber<T>
    {
        EventHandler<PropertyEditorValueChangedEventArgs> apply = (_, _) => setting.Value = field.Value;
        field.ValueChanged += apply;
        return new CompositeDisposable(
            setting.Subscribe(value => field.Value = value),
            Disposable.Create(() => field.ValueChanged -= apply));
    }
}
