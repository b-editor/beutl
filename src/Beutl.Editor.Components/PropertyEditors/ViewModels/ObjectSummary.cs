using System.Numerics;
using Beutl.Animation;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// Says in a few characters what an object is set to, for its row while that is shut.
internal static class ObjectSummary
{
    public static IObservable<string?> Observe(EngineObject? obj)
        => obj is null
            ? Observable.Return<string?>(null)
            : Observable.FromEventPattern(h => obj.Edited += h, h => obj.Edited -= h)
                .Select(_ => 0)
                .StartWith(0)
                .Select(_ => Describe(obj))
                .DistinctUntilChanged();

    public static string? Describe(EngineObject obj)
    {
        if (!obj.IsEnabled.Value) return Strings.Off;

        IReadOnlyList<IProperty> properties = obj.GetDisplayProperties();
        IProperty[] numbers = [.. properties.Where(property => FormatNumber(property) is not null)];
        // An object with one number, or one pair of them, is that number.
        if (numbers is [_] || (numbers is [var first, _, ..] && PropertyPair.Find(first)?.Properties.SequenceEqual(numbers) == true))
            return numbers.Any(IsNotOneValue) ? null : string.Join(", ", numbers.Select(FormatNumber));

        // Any other is what was changed first in it.
        IProperty? changed = numbers.FirstOrDefault(
            property => !IsNotOneValue(property) && !Equals(property.Value, property.DefaultValue));
        if (changed is null) return null;

        string name = Property.GetLocalizedName(changed);
        string number = FormatNumber(changed)!;
        return name == TypeDisplayHelpers.GetLocalizedName(obj.GetType()) ? number : $"{name} {number}";
    }

    // A value that moves or follows an expression is another one at another time.
    private static bool IsNotOneValue(IProperty property)
        => property is IExpressionProperty { HasExpression: true } || property.GetPropertyAnimation() is not null;

    private static string? FormatNumber(IProperty property)
        => FormatNumber(property.Value, PropertyEditorViewModel.FindUnitSymbol(property.GetAttributes()));

    // Null for what is neither a number nor a pair of them.
    public static string? FormatNumber(object? value, string? unit)
    {
        return value switch
        {
            float or double or decimal or int or long or short or byte or uint => Format((IFormattable)value, unit),
            MediaTime time when unit is not null => Format(time.ToSeconds(), unit),
            Point point => Pair(point.X, point.Y),
            Graphics.Vector vector => Pair(vector.X, vector.Y),
            Size size => Pair(size.Width, size.Height),
            Vector2 vector => Pair(vector.X, vector.Y),
            PixelPoint point => Pair(point.X, point.Y),
            PixelSize size => Pair(size.Width, size.Height),
            _ => null,
        };

        string Pair(IFormattable x, IFormattable y) => $"{Format(x, unit)}, {Format(y, unit)}";
    }

    private static string Format(IFormattable number, string? unit)
        => number.ToString("0.##", CultureInfo.InvariantCulture) + unit;
}
