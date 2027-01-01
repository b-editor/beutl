using System.Globalization;
using Beutl.Editor.PropertyEditors;
using Beutl.Language;

namespace Beutl.Editor;

// The names that the history gives the edits of a setting, by which the user finds the one to go back to.
internal static class EditNames
{
    // What the usage statistics tell of such an edit. They never have the name, which can be one that the user gave.
    public const string Expression = "CommandNames." + nameof(CommandNames.EditProperty);

    public static string Change(string? name)
        => string.IsNullOrWhiteSpace(name)
            ? CommandNames.EditProperty
            : string.Format(CultureInfo.CurrentCulture, CommandNames.EditPropertyFormat, name);

    public static string Change(IProperty property) => Change(Property.GetLocalizedName(property));

    // That of the editor whose services these are, or the general one.
    public static string Of(IServiceProvider services)
        => (services as PropertyEditorViewModel)?.EditName ?? CommandNames.EditProperty;
}
