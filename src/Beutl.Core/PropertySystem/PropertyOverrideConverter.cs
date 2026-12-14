using System.ComponentModel;
using System.Globalization;

namespace Beutl;

// Converts an effective scene parameter value (string / number / bool / Color and the like)
// to the type of the property it is bound to, for one evaluation. A value that cannot be
// converted is not an override: the property evaluates as it does without one.
internal static class PropertyOverrideConverter
{
    public static bool TryGetOverride<T>(EvaluationContext context, IProperty<T> property, out T value)
    {
        value = default!;
        if (context.PropertyOverrides is not { } overrides || overrides.Count == 0)
            return false;

        CoreObject? owner = property.GetOwnerObject();
        if (owner is null)
            return false;

        string name;
        try
        {
            name = property.Name;
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        return overrides.TryGetValue((owner.Id.Value, name), out object? raw)
               && TryConvert(raw, out value);
    }

    public static bool TryConvert<T>(object? raw, out T value)
    {
        value = default!;
        if (raw is null)
            return false;

        if (raw is T typed)
        {
            value = typed;
            return true;
        }

        Type target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        try
        {
            if (target.IsEnum)
            {
                if (raw is string text && Enum.TryParse(target, text, ignoreCase: true, out object? parsed))
                {
                    value = (T)parsed!;
                    return true;
                }

                if (raw is IConvertible)
                {
                    object? numeric = Convert.ChangeType(raw, Enum.GetUnderlyingType(target), CultureInfo.InvariantCulture);
                    value = (T)Enum.ToObject(target, numeric!);
                    return true;
                }

                return false;
            }

            if (target == typeof(string))
            {
                value = (T)(object)Convert.ToString(raw, CultureInfo.InvariantCulture)!;
                return true;
            }

            if (raw is IConvertible)
            {
                object? converted = Convert.ChangeType(raw, target, CultureInfo.InvariantCulture);
                if (converted is not null)
                {
                    value = (T)converted;
                    return true;
                }

                return false;
            }

            if (raw is string str)
            {
                TypeConverter converter = TypeDescriptor.GetConverter(target);
                if (converter.CanConvertFrom(typeof(string)))
                {
                    object? converted = converter.ConvertFromString(null, str);
                    if (converted is T convertedTyped)
                    {
                        value = convertedTyped;
                        return true;
                    }

                    if (converted is not null)
                    {
                        value = (T)converted;
                        return true;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException or ArgumentException)
        {
            return false;
        }

        return false;
    }
}
