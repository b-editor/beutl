using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace Beutl.Controls.Converters;

// Leaves the last value in place when the new one is null or empty text, for what is shown while its card leaves: a
// warning's text goes at the same moment as the warning, and the card would fade out empty.
public sealed class KeepLastConverter : IValueConverter
{
    public static readonly KeepLastConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is null or "" ? BindingOperations.DoNothing : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
