using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace Beutl.Controls.Converters;

// Takes the first value while the second is true and leaves the last one in place after that, for what is shown while its
// bar leaves: it goes at the same moment as the bar, which would close empty.
public sealed class TakeWhileConverter : IMultiValueConverter
{
    public static readonly TakeWhileConverter Instance = new();

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        => values is [var value, true] ? value : BindingOperations.DoNothing;
}
