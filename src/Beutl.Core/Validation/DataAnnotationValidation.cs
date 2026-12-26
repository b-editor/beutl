using System.ComponentModel.DataAnnotations;

namespace Beutl.Validation;

internal static class DataAnnotationValidation
{
    // The error message attribute gives for value, named after the property or else T.
    public static string? ValidateWithAttribute<T>(ValidationAttribute? attribute, ValidationContext context, T? value)
    {
        if (attribute == null)
        {
            return null;
        }

        if (!attribute.RequiresValidationContext)
        {
            // A time property's [Range] gives its limits as TimeSpan strings.
            object? checkedValue =
                value is MediaTime time
                && attribute is RangeAttribute { OperandType: var type }
                && type == typeof(TimeSpan)
                    ? time.ToTimeSpan()
                    : value;
            if (!attribute.IsValid(checkedValue))
            {
                return attribute.FormatErrorMessage(context.Property?.Name ?? typeof(T).Name);
            }
            else
            {
                return null;
            }
        }
        else
        {
            throw new InvalidOperationException(
                "System.ComponentModel.DataAnnotations.ValidationContext required validation is not yet supported."
            );
        }
    }
}
